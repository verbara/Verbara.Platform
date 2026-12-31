using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Channels.Core;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Conversations.Stores;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Platform.Switchboard;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Conversations;

/// <summary>
/// tenants-with-a-payment-warning-are-served task 2.4 (spec <c>tenant-lifecycle</c>, "Work that waited while a tenant was
/// not processed MUST follow the ordinary timeouts"): the first timeout pass that reaches old work, through the real host
/// graph on the in-memory stores, with a set clock. The conversations are WebChat ones, the channel a CSAT survey reaches.
/// </summary>
public sealed class ServedTenantBacklogTests : IDisposable
{
    private static readonly TenantId Tenant = new(AuthenticatedPlatformApiFactory.TestTenantId);
    private static readonly EntityId AgentId = EntityId.From("agent-backlog");
    private static readonly TimeSpan TwoDays = TimeSpan.FromDays(2);

    private readonly Factory _factory = new();

    public void Dispose() => _factory.Dispose();

    /// <summary>The host with a clock the test advances and one connector, WebChat's, that records what it is asked to send.</summary>
    private sealed class Factory : AuthenticatedPlatformApiFactory
    {
        public InactivityCloseHostTests.FakeClock Clock { get; } = new(DateTimeOffset.UtcNow);

        public List<EntityId> SentTo { get; } = [];

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var connector = Substitute.For<IChannelConnector>();
            connector.Channel.Returns(ChannelType.WebChat);
            connector.SendAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                SentTo.Add(call.ArgAt<OutboundMessage>(0).ConversationId);
                return new SendResult(Success: true, ExternalMessageId: "sent", ErrorCode: null, ErrorMessage: null);
            });
            builder.ConfigureServices((_, services) =>
            {
                services.RemoveAll<IClock>();
                services.AddSingleton<IClock>(Clock);
                services.RemoveAll<IChannelConnector>();
                services.AddSingleton(connector);
            });
            return base.CreateHost(builder);
        }
    }

    [Fact]
    public async Task ProcessTimeoutsAsync_ShouldAbandonWithNoMessageAndNoSurvey_WhenAConversationWaitedForTwoDays()
    {
        await SetTenantStatusAsync(TenantStatus.Warning);
        var queueId = await SeedQueueAsync(csatEnabled: true);
        await SeedSurveyAsync();
        var waiting = await SeedConversationAsync(queueId, ConversationState.Queued, TwoDays);
        // The controls: a wrap-up whose close is surveyed, and an open chat an agent can write to.
        var surveyed = await SeedConversationAsync(queueId, ConversationState.WrapUp, TwoDays);
        var open = await SeedConversationAsync(queueId, ConversationState.Active, TimeSpan.FromMinutes(1));
        await using var signals = await SignalCapture.StartAsync(_factory.Services);

        await ProcessTimeoutsAsync();

        (await LoadAsync(waiting)).State.Should().Be(ConversationState.Abandoned);
        (await signals.WaitForAnyAsync()).Should().BeTrue("the control's close is surveyed, so the CSAT source is listening");
        signals.Taken().Select(s => s.ConversationId).Should().Equal(surveyed.Value);

        await _factory.Services.GetRequiredService<IConversationService>().SendMessageAsync(
            open, Tenant, new MessageEnvelope([new TextBlock("hello")]), AgentId, ConversationOwnerKind.Agent, CancellationToken.None);
        _factory.SentTo.Should().Equal([open], "the connector records a message that is sent, and the pass sent none");
        (await _factory.Services.GetRequiredService<IMessageStore>()
            .GetConversationMessagesAsync(Tenant, waiting, 10, 0, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessTimeoutsAsync_ShouldAbandonAnOldOffer_WhenTheTenantGoesFromSuspendedToWarning()
    {
        var services = _factory.Services;
        var queueId = await SeedQueueAsync(csatEnabled: true);
        await services.GetRequiredService<IAgentStore>().SaveAsync(new Agent
        {
            AgentId = AgentId,
            TenantId = Tenant,
            UserId = EntityId.From(AuthenticatedPlatformApiFactory.TestUserId),
            DisplayName = "Backlog agent",
            State = AgentState.Available,
            CreatedAt = _factory.Clock.UtcNow,
        }, CancellationToken.None);
        var conversation = await SeedConversationAsync(queueId, ConversationState.Queued, TimeSpan.Zero);
        var offer = await services.GetRequiredService<IConversationSwitchboard>()
            .OfferToAgentAsync(conversation, Tenant, AgentId, CancellationToken.None);
        offer.Success.Should().BeTrue(offer.FailureReason);
        await SetTenantStatusAsync(TenantStatus.Suspended);
        _factory.Clock.Advance(TimeSpan.FromHours(1));

        await ProcessTimeoutsAsync();
        ConversationOffer.IsOfferedTo(await LoadAsync(conversation), AgentId)
            .Should().BeTrue("a suspended tenant is not processed, so the offer stays open");

        await SetTenantStatusAsync(TenantStatus.Warning);
        var expired = new List<string>();
        using var subscription = services.GetRequiredService<PlatformEventBus>().Events.Subscribe(e =>
        {
            if (e is ConversationOfferExpiredEvent offerExpired)
                expired.Add($"{offerExpired.ConversationId} of {offerExpired.AgentId}");
        });
        await ProcessTimeoutsAsync();

        var after = await LoadAsync(conversation);
        after.State.Should().Be(ConversationState.Abandoned);
        ConversationOffer.IsOfferedTo(after, AgentId).Should().BeFalse();
        expired.Should().Equal($"{conversation.Value} of {AgentId.Value}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessTimeoutsAsync_ShouldCloseAndPushOneSignalWithTheQueueSetting_WhenAWrapUpIsTwoDaysOld(bool csatEnabled)
    {
        await SetTenantStatusAsync(TenantStatus.Warning);
        var queueId = await SeedQueueAsync(csatEnabled);
        await SeedSurveyAsync();
        var wrapUp = await SeedConversationAsync(queueId, ConversationState.WrapUp, TwoDays);
        await using var signals = await SignalCapture.StartAsync(_factory.Services);

        await ProcessTimeoutsAsync();
        (await signals.WaitForAnyAsync()).Should().BeTrue("the close pushes a signal");
        await ProcessTimeoutsAsync();

        (await LoadAsync(wrapUp)).State.Should().Be(ConversationState.Closed);
        signals.Taken().Select(s => (s.ConversationId, s.CsatEnabled)).Should().Equal((wrapUp.Value, csatEnabled));
    }

    // The host composes the worker as a hosted service, which the test host strips; build it over the same singletons.
    private Task ProcessTimeoutsAsync() =>
        ActivatorUtilities.CreateInstance<ConversationTimeoutWorker>(_factory.Services).ProcessTimeoutsAsync(CancellationToken.None);

    private async Task SetTenantStatusAsync(TenantStatus status) =>
        await _factory.Services.GetRequiredService<ITenantStore>().UpsertAsync(
            new Tenant { TenantId = Tenant.Value, Name = Tenant.Value, Status = status, Type = TenantType.Customer });

    private async Task<EntityId> SeedQueueAsync(bool csatEnabled)
    {
        var queue = new Queue
        {
            QueueId = EntityId.From("queue-backlog"),
            TenantId = Tenant,
            Name = "backlog",
            IsActive = true,
            Csat = new CsatConfig(Enabled: csatEnabled, PreferredChannel: "webchat", SamplingRatePercent: 100),
            CreatedAt = _factory.Clock.UtcNow,
        };
        await _factory.Services.GetRequiredService<IQueueStore>().SaveAsync(queue, CancellationToken.None);
        return queue.QueueId;
    }

    private Task SeedSurveyAsync() =>
        _factory.Services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
        {
            SurveyId = EntityId.From("survey-backlog"),
            TenantId = Tenant,
            Name = "Customer Satisfaction",
            Type = SurveyType.Csat,
            Questions = [],
        }, CancellationToken.None);

    /// <summary>
    /// A WebChat conversation that came through the queue and has been in <paramref name="state"/> for
    /// <paramref name="age"/>: owned by the queue while it waits, by the agent afterwards.
    /// </summary>
    private async Task<EntityId> SeedConversationAsync(EntityId queueId, ConversationState state, TimeSpan age)
    {
        var since = _factory.Clock.UtcNow - age;
        var contact = new Contact { ContactId = EntityId.New(), TenantId = Tenant, CreatedAt = since };
        contact.AddAddress(new ChannelAddress(ChannelType.WebChat, $"webchat-{Guid.NewGuid()}"));
        await _factory.Services.GetRequiredService<IContactStore>().SaveAsync(contact, CancellationToken.None);

        var conversation = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = Tenant,
            ContactId = contact.ContactId,
            Channel = ChannelType.WebChat,
            Owner = ConversationOwner.ForQueue(queueId),
            State = state,
            CreatedAt = since,
            UpdatedAt = since,
            LastMessageAt = since,
        };
        var store = _factory.Services.GetRequiredService<IConversationStore>();
        await store.SaveAsync(conversation, CancellationToken.None);
        if (state != ConversationState.Queued)
        {
            // The store keeps the last queue that owned the row, which is where the CSAT setting is read.
            conversation.Owner = ConversationOwner.ForAgent(AgentId);
            await store.SaveAsync(conversation, CancellationToken.None);
        }

        return conversation.ConversationId;
    }

    private async Task<Conversation> LoadAsync(EntityId conversationId) =>
        (await _factory.Services.GetRequiredService<IConversationStore>()
            .GetByIdAsync(Tenant, conversationId, CancellationToken.None))!;

    /// <summary>Runs the host's CSAT source, which the test host strips as a hosted service, and keeps what it pushes.</summary>
    private sealed class SignalCapture : IAsyncDisposable
    {
        private readonly CsatConversationEndSource _source;
        private readonly List<CsatConversationEndedSignal> _signals = [];
        private readonly IDisposable _subscription;

        private SignalCapture(CsatConversationEndSource source)
        {
            _source = source;
            _subscription = source.Ended.Subscribe(s =>
            {
                lock (_signals)
                    _signals.Add(s);
            });
        }

        public static async Task<SignalCapture> StartAsync(IServiceProvider services)
        {
            var source = services.GetRequiredService<CsatConversationEndSource>();
            var capture = new SignalCapture(source);
            await source.StartAsync(CancellationToken.None);
            // ExecuteAsync runs off the start call: wait for its subscription.
            (await WaitUntilAsync(() => source.IsSubscribed)).Should().BeTrue();
            return capture;
        }

        public Task<bool> WaitForAnyAsync() => WaitUntilAsync(() => Taken().Count > 0);

        public IReadOnlyList<CsatConversationEndedSignal> Taken()
        {
            lock (_signals)
                return [.. _signals];
        }

        public async ValueTask DisposeAsync()
        {
            _subscription.Dispose();
            await _source.StopAsync(CancellationToken.None);
        }

        private static async Task<bool> WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (!predicate() && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(20); // fence-allow: LOOP-DRIVER — poll pacing for the CSAT source's fire-and-forget handler
            return predicate();
        }
    }
}
