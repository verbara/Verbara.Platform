using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Stores;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.8 (design D11's removal rule), run against every store:
/// <see cref="IConversationStore.TryRemoveRescueRowAsync"/> removes a rescue row only when the stored row is the tenant's,
/// marked <c>direction = callback-rescue</c>, in one of the allowed states (only <c>Queued</c> and <c>Abandoned</c> may be
/// named), holds no message and, when asked, is unlinked. Then the two shapes of the voice bridge's whole-row save around
/// a removal: the call-end save re-creates the row <c>Abandoned</c>, the link save re-creates it <c>Queued</c> and linked
/// until the call's end saves it <c>Abandoned</c>; never a <c>Queued</c> unlinked row, and the settle repeat removes what
/// was re-created.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests, where the race tests with separately loaded entities live.</remarks>
public abstract class RescueRowRemovalStoreContract
{
    public static readonly TenantId Tenant = new("t-rescue-row");
    private static readonly TenantId OtherTenant = new("t-rescue-row-other");
    private static readonly DateTimeOffset Dialed = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The states the observer removes in, on an observed failure.</summary>
    public static readonly ConversationState[] ObserverStates = [ConversationState.Queued, ConversationState.Abandoned];

    private static readonly ConversationState[] s_queuedOnly = [ConversationState.Queued];

    /// <summary>A new, empty conversation store and the message store it consults.</summary>
    protected abstract Task<(IConversationStore Conversations, IMessageStore Messages)> NewStoresAsync();

    /// <summary>A rescue row as the originator saves it, in <paramref name="state"/>, linked when <paramref name="linkedId"/> is set.</summary>
    public static Conversation NewRescueRow(
        ConversationState state = ConversationState.Queued, string? linkedId = null, TenantId? tenant = null,
        string? direction = CallbackRescueRow.Direction)
    {
        var conversation = new Conversation
        {
            ConversationId = EntityId.From($"rescue-{Guid.NewGuid():N}"),
            TenantId = tenant ?? Tenant,
            ContactId = EntityId.From($"contact-{Guid.NewGuid():N}"),
            Channel = ChannelType.Voice,
            State = state,
            Owner = state is ConversationState.Queued or ConversationState.Abandoned
                ? null
                : ConversationOwner.ForAgent(EntityId.From("agent-took-it")),
            CreatedAt = Dialed,
            UpdatedAt = Dialed,
            QueuePriority = -1,
            VoiceLinkedId = linkedId,
        };
        if (direction is not null)
            conversation.SetMetadata(CallbackRescueRow.DirectionKey, direction);
        conversation.SetMetadata("rescuedFrom", "orig-1");
        conversation.SetMetadata(CallbackRescueKeys.CallbackAttempts, "1");
        return conversation;
    }

    private static async Task<Conversation> SeedAsync(IConversationStore store, Conversation conversation)
    {
        await store.SaveAsync(conversation, CancellationToken.None);
        return conversation;
    }

    [Theory]
    [InlineData(ConversationState.Queued)]
    [InlineData(ConversationState.Abandoned)]
    public async Task TryRemoveRescueRowAsync_ShouldRemoveTheRow_WhenItIsAnEmptyRescueRowInAnAllowedState(ConversationState state)
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(state, linkedId: $"linked-{Guid.NewGuid():N}"));

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, requireUnlinked: false, CancellationToken.None))
            .Should().BeTrue();

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(ConversationState.Offered)]
    [InlineData(ConversationState.Active)]
    [InlineData(ConversationState.WrapUp)]
    [InlineData(ConversationState.Resolved)]
    [InlineData(ConversationState.Closed)]
    public async Task TryRemoveRescueRowAsync_ShouldKeepTheRow_WhenAnAgentTookIt(ConversationState state)
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(state, linkedId: $"linked-{Guid.NewGuid():N}"));

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, requireUnlinked: false, CancellationToken.None))
            .Should().BeFalse("a row an agent took is never removed, whoever calls");

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!.State.Should().Be(state);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("outbound")]
    [InlineData("")]
    public async Task TryRemoveRescueRowAsync_ShouldKeepTheRow_WhenItIsNotMarkedAsARescueRow(string? direction)
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(direction: direction));

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, requireUnlinked: false, CancellationToken.None))
            .Should().BeFalse("only a row marked direction = callback-rescue is a rescue row");

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldKeepTheRow_WhenItHoldsAMessage()
    {
        var (store, messages) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow());
        await messages.SaveAsync(new Message
        {
            MessageId = EntityId.New(),
            ConversationId = row.ConversationId,
            TenantId = Tenant,
            Direction = MessageDirection.Inbound,
            Channel = ChannelType.Voice,
            Content = new MessageEnvelope([new TextBlock("transcript")]),
            DeliveryStatus = MessageDeliveryStatus.Delivered,
            CreatedAt = Dialed.AddSeconds(5),
        }, CancellationToken.None);

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, requireUnlinked: false, CancellationToken.None))
            .Should().BeFalse("a row holding a message is never discarded");

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldKeepALinkedQueuedRow_WhenUnlinkedIsRequired()
    {
        var (store, _) = await NewStoresAsync();
        var linked = await SeedAsync(store, NewRescueRow(linkedId: $"linked-{Guid.NewGuid():N}"));
        var unlinked = await SeedAsync(store, NewRescueRow());

        (await store.TryRemoveRescueRowAsync(Tenant, linked.ConversationId, s_queuedOnly, requireUnlinked: true, CancellationToken.None))
            .Should().BeFalse("the deadline sweep removes only the unlinked ghost: a linked row has a call");
        (await store.TryRemoveRescueRowAsync(Tenant, unlinked.ConversationId, s_queuedOnly, requireUnlinked: true, CancellationToken.None))
            .Should().BeTrue();

        (await store.GetByIdAsync(Tenant, linked.ConversationId, CancellationToken.None)).Should().NotBeNull();
        (await store.GetByIdAsync(Tenant, unlinked.ConversationId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldKeepAnAbandonedRow_WhenOnlyQueuedIsAllowed()
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(ConversationState.Abandoned));

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, s_queuedOnly, requireUnlinked: false, CancellationToken.None))
            .Should().BeFalse("the state predicate is the caller's list, not any removable state");

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldRemoveNothing_WhenTheIdIsAnotherTenants()
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(tenant: OtherTenant));

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, requireUnlinked: false, CancellationToken.None))
            .Should().BeFalse("the removal is tenant-scoped");

        (await store.GetByIdAsync(OtherTenant, row.ConversationId, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldReturnFalse_WhenTheRowIsMissingOrAlreadyRemoved()
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow());

        (await store.TryRemoveRescueRowAsync(Tenant, EntityId.From("rescue-never-saved"), ObserverStates, false, CancellationToken.None))
            .Should().BeFalse();
        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, false, CancellationToken.None))
            .Should().BeTrue();
        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, false, CancellationToken.None))
            .Should().BeFalse("a repeat on a removed row is a no-op");
    }

    public static TheoryData<ConversationState[]> InvalidStateLists() => new()
    {
        Array.Empty<ConversationState>(),
        new[] { ConversationState.Queued, ConversationState.Active },
        new[] { ConversationState.WrapUp },
        new[] { ConversationState.Offered },
    };

    [Theory]
    [MemberData(nameof(InvalidStateLists))]
    public async Task TryRemoveRescueRowAsync_ShouldThrowAndRemoveNothing_WhenTheStatesAreEmptyOrNotRemovable(ConversationState[] states)
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow());

        var act = () => store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, states, false, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().NotBeNull();
    }

    /// <summary>
    /// The voice bridge's <c>CallEnded</c> wrap-up: loaded by the linked id, a never-answered row transitioned
    /// <c>Abandoned</c> and saved whole (<c>VoiceConversationBridge</c>'s end handler).
    /// </summary>
    public static async Task<Conversation?> BridgeEndLoadAsync(IConversationStore store, string linkedId) =>
        await store.FindByVoiceLinkedIdAsync(Tenant, linkedId, CancellationToken.None);

    /// <summary>The save half of <see cref="BridgeEndLoadAsync"/>.</summary>
    public static Task BridgeEndSaveAsync(IConversationStore store, Conversation loaded)
    {
        var at = Dialed.AddSeconds(30);
        loaded.TransitionTo(ConversationState.Abandoned, at);
        loaded.UpdatedAt = at;
        return store.SaveAsync(loaded, CancellationToken.None);
    }

    /// <summary>The save half of the voice bridge's <c>CallStarted</c> link: stamps the linked id and saves whole.</summary>
    public static Task BridgeLinkSaveAsync(IConversationStore store, Conversation loaded, string linkedId)
    {
        loaded.VoiceLinkedId = linkedId;
        loaded.UpdatedAt = Dialed.AddSeconds(2);
        return store.SaveAsync(loaded, CancellationToken.None);
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldRemoveTheAbandonedRowOnTheRepeat_WhenTheCallEndSaveLandsAfterTheRemoval()
    {
        var (store, _) = await NewStoresAsync();
        var linkedId = $"linked-{Guid.NewGuid():N}";
        var row = await SeedAsync(store, NewRescueRow(linkedId: linkedId));

        var loadedByBridge = await BridgeEndLoadAsync(store, linkedId);
        loadedByBridge.Should().NotBeNull();
        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, false, CancellationToken.None))
            .Should().BeTrue("the observer removes the row of the failed dial");
        await BridgeEndSaveAsync(store, loadedByBridge!);

        var recreated = await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None);
        recreated.Should().NotBeNull("the bridge's upsert re-creates the row it loaded before the removal");
        recreated!.State.Should().Be(ConversationState.Abandoned, "the call-end save re-creates it Abandoned, never Queued");

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, false, CancellationToken.None))
            .Should().BeTrue("the settle repeat removes what the bridge re-created");
        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldRemoveTheRowOnTheRepeat_WhenTheLinkSaveLandsAfterTheRemoval()
    {
        // Spec audit round 3, F2: the link shape re-creates the row Queued AND linked until the call's end saves it
        // Abandoned. What holds is: never a Queued unlinked row, and no row after the settle repeat.
        var (store, _) = await NewStoresAsync();
        var linkedId = $"linked-{Guid.NewGuid():N}";
        var row = await SeedAsync(store, NewRescueRow());

        var loadedByLink = await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None);
        loadedByLink.Should().NotBeNull();
        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, false, CancellationToken.None))
            .Should().BeTrue();
        await BridgeLinkSaveAsync(store, loadedByLink!, linkedId);

        var relinked = await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None);
        relinked.Should().NotBeNull("the link's upsert re-creates the row it loaded before the removal");
        relinked!.State.Should().Be(ConversationState.Queued);
        relinked.VoiceLinkedId.Should().Be(linkedId, "the re-created Queued row is linked, never a Queued unlinked one");

        // The call's CallEnded, serialized after the link under the bridge's per-call lock, finds it by the linked id.
        var loadedByEnd = await BridgeEndLoadAsync(store, linkedId);
        loadedByEnd.Should().NotBeNull();
        await BridgeEndSaveAsync(store, loadedByEnd!);
        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!.State
            .Should().Be(ConversationState.Abandoned);

        (await store.TryRemoveRescueRowAsync(Tenant, row.ConversationId, ObserverStates, false, CancellationToken.None))
            .Should().BeTrue("the settle repeat removes what the bridge re-created");
        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None)).Should().BeNull();
    }

    // ─── task 2.4: the answered rescue is linked by its outcome (design D4) ─────────────

    [Theory]
    [InlineData(ConversationState.Queued)]
    [InlineData(ConversationState.Active)]
    public async Task TryLinkRescueRowAsync_ShouldLinkTheRowAndChangeNothingElse_WhenItIsAnUnlinkedRescueRow(ConversationState state)
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(state));
        var linkedId = $"rescue-{Guid.NewGuid():N}";

        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, linkedId, CancellationToken.None)).Should().BeTrue();

        var linked = (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!;
        linked.VoiceLinkedId.Should().Be(linkedId);
        linked.State.Should().Be(state, "the link writes only the linked id");
        linked.UpdatedAt.Should().Be(Dialed);
        linked.Metadata.Should().Contain(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction)
            .And.Contain(CallbackRescueKeys.CallbackAttempts, "1");
        (await store.FindByVoiceLinkedIdAsync(Tenant, linkedId, CancellationToken.None))!.ConversationId
            .Should().Be(row.ConversationId);
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepTheDialedNumberOfARescueRow_WhenTheRowIsLinkedAndSavedAgain()
    {
        // rescue-callback-follow-ups task 2.8 (design D12): the number a drop of the rescue call is called back on.
        var (store, _) = await NewStoresAsync();
        var row = NewRescueRow();
        row.SetMetadata(CallbackRescueKeys.RescueDialedNumber, "+5715550123");
        await SeedAsync(store, row);
        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, $"rescue-{row.ConversationId.Value}", CancellationToken.None))
            .Should().BeTrue();

        var loaded = (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!;
        loaded.Metadata.Should().Contain("rescueDialedNumber", "+5715550123");
        loaded.SetMetadata(CallbackRescueKeys.PendingCallbackEval, "true");
        await store.SaveAsync(loaded, CancellationToken.None);

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!.Metadata.Should()
            .Contain("rescueDialedNumber", "+5715550123").And.Contain(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
    }

    [Fact]
    public async Task TryLinkRescueRowAsync_ShouldKeepTheExistingLink_WhenTheRowIsAlreadyLinked()
    {
        var (store, _) = await NewStoresAsync();
        var bridgeLink = $"linked-{Guid.NewGuid():N}";
        var row = await SeedAsync(store, NewRescueRow(linkedId: bridgeLink));

        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, $"rescue-{Guid.NewGuid():N}", CancellationToken.None))
            .Should().BeFalse("an existing link is never replaced");
        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, bridgeLink, CancellationToken.None))
            .Should().BeFalse("a repeat of the same link changes nothing");

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!.VoiceLinkedId.Should().Be(bridgeLink);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("outbound")]
    public async Task TryLinkRescueRowAsync_ShouldLinkNothing_WhenTheRowIsNotARescueRow(string? direction)
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(direction: direction));

        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, $"rescue-{Guid.NewGuid():N}", CancellationToken.None))
            .Should().BeFalse();
        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!.VoiceLinkedId.Should().BeNull();
    }

    [Fact]
    public async Task TryLinkRescueRowAsync_ShouldLinkNothing_WhenAnotherConversationHoldsTheCall()
    {
        // Spec "The call-start read lost the race": exactly one conversation holds the answered call's linked id.
        var (store, _) = await NewStoresAsync();
        var linkedId = $"rescue-{Guid.NewGuid():N}";
        var other = await SeedAsync(store, NewRescueRow(linkedId: linkedId, direction: "outbound"));
        var row = await SeedAsync(store, NewRescueRow());

        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, linkedId, CancellationToken.None)).Should().BeFalse();

        (await store.GetByIdAsync(Tenant, row.ConversationId, CancellationToken.None))!.VoiceLinkedId.Should().BeNull();
        (await store.FindByVoiceLinkedIdAsync(Tenant, linkedId, CancellationToken.None))!.ConversationId
            .Should().Be(other.ConversationId);
    }

    [Fact]
    public async Task TryLinkRescueRowAsync_ShouldLinkNothing_WhenTheIdIsAnotherTenantsOrMissing()
    {
        var (store, _) = await NewStoresAsync();
        var row = await SeedAsync(store, NewRescueRow(tenant: OtherTenant));

        (await store.TryLinkRescueRowAsync(Tenant, row.ConversationId, $"rescue-{Guid.NewGuid():N}", CancellationToken.None))
            .Should().BeFalse();
        (await store.TryLinkRescueRowAsync(Tenant, EntityId.From("rescue-never-saved"), "rescue-x", CancellationToken.None))
            .Should().BeFalse();
        (await store.GetByIdAsync(OtherTenant, row.ConversationId, CancellationToken.None))!.VoiceLinkedId.Should().BeNull();
    }
}
