using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.5 (design D7, cancel-on-return), run against every store:
/// <see cref="IConversationStore.FindOpenOutsideRescueChainAsync"/> finds the contact's newest conversation on any channel
/// that is neither terminal nor <c>Resolved</c>, leaving out the original and the rescue rows of its chain.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class RescueCancelLookupStoreContract
{
    private static readonly TenantId Tenant = new("t-rescue-cancel");
    private static readonly TenantId OtherTenant = new("t-rescue-cancel-other");
    private static readonly DateTimeOffset Dropped = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A new, empty conversation store.</summary>
    protected abstract Task<IConversationStore> NewStoreAsync();

    private static Conversation NewConversation(
        EntityId contactId, ConversationState state, ChannelType channel = ChannelType.Voice, TenantId? tenant = null,
        DateTimeOffset? createdAt = null, string? rescuedFrom = null)
    {
        var at = createdAt ?? Dropped;
        var conversation = new Conversation
        {
            ConversationId = EntityId.From($"conv-{Guid.NewGuid():N}"),
            TenantId = tenant ?? Tenant,
            ContactId = contactId,
            Channel = channel,
            State = state,
            CreatedAt = at,
            UpdatedAt = at,
        };
        if (rescuedFrom is not null)
        {
            conversation.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
            conversation.SetMetadata(CallbackRescueRow.RescuedFromKey, rescuedFrom);
        }

        return conversation;
    }

    private static async Task<Conversation> SeedAsync(IConversationStore store, Conversation conversation)
    {
        await store.SaveAsync(conversation, CancellationToken.None);
        return conversation;
    }

    /// <summary>The dropped original (WrapUp, under rescue) and one rescue row of its chain, both of one new contact.</summary>
    private static async Task<(EntityId Contact, Conversation Original)> SeedChainAsync(IConversationStore store)
    {
        var contact = EntityId.From($"contact-{Guid.NewGuid():N}");
        var original = NewConversation(contact, ConversationState.WrapUp, createdAt: Dropped - TimeSpan.FromMinutes(5));
        original.SetMetadata(CallbackRescueKeys.PendingCallbackEval, "true");
        await SeedAsync(store, original);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Queued, createdAt: Dropped + TimeSpan.FromMinutes(1), rescuedFrom: original.ConversationId.Value));
        return (contact, original);
    }

    private static Task<RescueReturnLookup?> FindAsync(IConversationStore store, EntityId contact, Conversation original, TenantId? tenant = null) =>
        store.FindOpenOutsideRescueChainAsync(tenant ?? Tenant, contact, original.ConversationId, Dropped, CancellationToken.None);

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenOnlyTheOriginalAndItsRescueRowsAreOpen()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);

        (await FindAsync(store, contact, original)).Should().BeNull();
    }

    [Theory]
    [InlineData(ConversationState.Queued, ChannelType.Voice)]
    [InlineData(ConversationState.Offered, ChannelType.Voice)]
    [InlineData(ConversationState.Active, ChannelType.Voice)]
    [InlineData(ConversationState.WrapUp, ChannelType.Voice)]
    [InlineData(ConversationState.Active, ChannelType.WhatsApp)]
    [InlineData(ConversationState.WaitingForCustomer, ChannelType.WebChat)]
    [InlineData(ConversationState.Snoozed, ChannelType.Email)]
    [InlineData(ConversationState.Escalated, ChannelType.Sms)]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnTheOtherConversation_WhenTheContactHasOneOpenOnAnyChannel(
        ConversationState state, ChannelType channel)
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var other = await SeedAsync(store, NewConversation(contact, state, channel, createdAt: Dropped + TimeSpan.FromSeconds(10)));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(other.ConversationId, RescueReturnKind.Returned));
    }

    [Theory]
    [InlineData(ConversationState.Resolved)]
    [InlineData(ConversationState.Closed)]
    [InlineData(ConversationState.Abandoned)]
    [InlineData(ConversationState.Merged)]
    [InlineData(ConversationState.Spam)]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheContactsOtherConversationIsResolvedOrTerminal(
        ConversationState state)
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(contact, state, ChannelType.WhatsApp, createdAt: Dropped + TimeSpan.FromSeconds(10)));

        (await FindAsync(store, contact, original)).Should().BeNull(
            "a Resolved conversation (an earlier rescue's original included) or a terminal one is not the customer being served");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnTheRow_WhenItIsTheRescueRowOfAnotherOriginal()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var otherChainRow = await SeedAsync(store, NewConversation(
            contact, ConversationState.Queued, createdAt: Dropped + TimeSpan.FromSeconds(10), rescuedFrom: "another-original"));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(otherChainRow.ConversationId, RescueReturnKind.Returned));
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOpenConversationIsAnotherContactsOrAnotherTenants()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(EntityId.From($"contact-{Guid.NewGuid():N}"), ConversationState.Active));
        await SeedAsync(store, NewConversation(contact, ConversationState.Active, tenant: OtherTenant));

        (await FindAsync(store, contact, original)).Should().BeNull();
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnTheNewest_WhenTheContactHasTwoOtherOpenConversations()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(contact, ConversationState.WaitingForCustomer, ChannelType.WhatsApp, createdAt: Dropped - TimeSpan.FromDays(1)));
        var newest = await SeedAsync(store, NewConversation(contact, ConversationState.Queued, createdAt: Dropped + TimeSpan.FromSeconds(10)));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newest.ConversationId, RescueReturnKind.Returned));
    }
}
