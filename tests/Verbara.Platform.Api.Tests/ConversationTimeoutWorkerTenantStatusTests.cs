using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Switchboard;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// tenants-with-a-payment-warning-are-served task 1.2: which tenants a timeout pass processes, over the real in-memory
/// tenant and conversation stores and the real switchboard, with the default timeouts.
/// </summary>
public sealed class ConversationTimeoutWorkerTenantStatusTests : IDisposable
{
    private static readonly TenantId Tenant = new("t-timeouts");
    private static readonly EntityId QueueId = EntityId.From("q1");
    private static readonly EntityId AgentId = EntityId.From("a1");
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryTenantStore _tenants = new();
    private readonly InMemoryConversationStore _conversations = new(new InMemoryMessageStore());
    private readonly PlatformEventBus _eventBus = new();

    public void Dispose() => _eventBus.Dispose();

    [Theory]
    [MemberData(nameof(TenantStatusCases.All), MemberType = typeof(TenantStatusCases))]
    public async Task ProcessTimeoutsAsync_ShouldApplyEveryTimeoutOnlyToAServedTenant_WhenTheTenantIsAtAStatus(
        TenantStatus status, bool served)
    {
        await _tenants.UpsertAsync(new Tenant { TenantId = Tenant.Value, Name = Tenant.Value, Status = status });
        var queued = await SeedAsync(ConversationState.Queued, ConversationOwner.ForQueue(QueueId), TimeSpan.FromSeconds(301));
        var offered = await SeedAsync(
            ConversationState.Offered, ConversationOwner.ForQueue(QueueId), TimeSpan.FromSeconds(31), offeredTo: AgentId);
        var wrapUp = await SeedAsync(ConversationState.WrapUp, ConversationOwner.ForAgent(AgentId), TimeSpan.FromSeconds(121));
        var idle = await SeedAsync(ConversationState.Active, ConversationOwner.ForAgent(AgentId), TimeSpan.FromHours(73));

        await CreateWorker().ProcessTimeoutsAsync(CancellationToken.None);

        var states = new States(
            await StateOfAsync(queued), await StateOfAsync(offered), await StateOfAsync(wrapUp), await StateOfAsync(idle));
        states.Should().Be(served
            ? new States(ConversationState.Abandoned, ConversationState.Queued, ConversationState.Closed, ConversationState.Closed)
            : new States(ConversationState.Queued, ConversationState.Offered, ConversationState.WrapUp, ConversationState.Active));
    }

    /// <summary>The state of each seeded conversation after the pass, named by what waited in it.</summary>
    private sealed record States(
        ConversationState QueuedFor301Seconds,
        ConversationState OfferedFor31Seconds,
        ConversationState WrapUpFor121Seconds,
        ConversationState IdleFor73Hours);

    private async Task<EntityId> SeedAsync(
        ConversationState state, ConversationOwner owner, TimeSpan age, EntityId? offeredTo = null)
    {
        var since = Now - age;
        var conversation = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = Tenant,
            ContactId = EntityId.New(),
            Channel = ChannelType.WebChat,
            Owner = owner,
            State = state,
            CreatedAt = since,
            UpdatedAt = since,
            LastMessageAt = since,
        };
        if (offeredTo is { } agentId)
        {
            conversation.SetMetadata(ConversationOffer.OfferedToKey, agentId.Value);
            conversation.SetMetadata(ConversationOffer.OfferedAtKey, since.ToString("O"));
        }

        await _conversations.SaveAsync(conversation, CancellationToken.None);
        return conversation.ConversationId;
    }

    private async Task<ConversationState> StateOfAsync(EntityId conversationId) =>
        (await _conversations.GetByIdAsync(Tenant, conversationId, CancellationToken.None))!.State;

    private ConversationTimeoutWorker CreateWorker()
    {
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        var switchboard = new ConversationSwitchboard(
            _conversations, Substitute.For<IAgentCapacityService>(), new InMemoryAgentStore(), clock, _eventBus,
            new FakeAgentAccountStatusLookup());
        return new ConversationTimeoutWorker(
            _conversations, _tenants, switchboard, _eventBus, clock, new ServiceHeartbeat(),
            Options.Create(new DistributionOptions()), NullLogger<ConversationTimeoutWorker>.Instance);
    }
}
