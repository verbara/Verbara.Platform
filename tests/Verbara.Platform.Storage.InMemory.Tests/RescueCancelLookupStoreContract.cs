using System.Globalization;
using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.5 (design D7, cancel-on-return), run against every store:
/// <see cref="IConversationStore.FindOpenOutsideRescueChainAsync"/> finds the contact's newest conversation on any channel
/// that is neither terminal nor <c>Resolved</c>, leaving out the original and the rescue rows of its chain; and what each
/// one means for the rescue, by the drop instant and the rescue's markers (rescue-callback-follow-ups design D1, D2).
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
        DateTimeOffset? createdAt = null, string? rescuedFrom = null, Action<Conversation>? configure = null, string? id = null)
    {
        var at = createdAt ?? Dropped;
        var conversation = new Conversation
        {
            ConversationId = EntityId.From(id ?? $"conv-{Guid.NewGuid():N}"),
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

        configure?.Invoke(conversation);
        return conversation;
    }

    /// <summary>A voice wrap-up inside its grace, as the bridge stamps it when the agent's leg ended normally.</summary>
    private static void OrdinaryDrop(Conversation conversation) => StampDrop(conversation, abnormal: false);

    /// <summary>A voice wrap-up inside its grace, as the bridge stamps it when the agent's leg ended abnormally.</summary>
    private static void AbnormalDrop(Conversation conversation) => StampDrop(conversation, abnormal: true);

    private static void StampDrop(Conversation conversation, bool abnormal)
    {
        conversation.SetMetadata(CallbackRescueKeys.PendingCallbackEval, "true");
        conversation.SetMetadata("agentLegAbnormal", abnormal ? "true" : "false");
        conversation.SetMetadata(
            CallbackRescueKeys.EvalSince,
            (conversation.CreatedAt + TimeSpan.FromMinutes(1)).ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>An abnormal drop the rescue took; the take keeps the pending mark.</summary>
    private static void TakenDrop(Conversation conversation)
    {
        AbnormalDrop(conversation);
        conversation.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
    }

    /// <summary>An original the rescue took and escalated to the supervisor (the pending mark is gone).</summary>
    private static void StuckOriginal(Conversation conversation)
    {
        AbnormalDrop(conversation);
        conversation.RemoveMetadata(CallbackRescueKeys.PendingCallbackEval);
        conversation.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
        conversation.SetMetadata(CallbackRescueKeys.CallbackStuck, "true");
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
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnTheRow_WhenItIsTheRescueRowOfAnotherOriginalThatAnAgentTook()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var otherChainRow = await SeedAsync(store, NewConversation(
            contact, ConversationState.Active, createdAt: Dropped + TimeSpan.FromSeconds(10), rescuedFrom: "another-original"));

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

    [Theory]
    [InlineData(RescueReturnKind.Returned)]
    [InlineData(RescueReturnKind.Pending)]
    [InlineData(RescueReturnKind.Superseded)]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnTheNewest_WhenTheContactHasTwoOtherOpenConversations(RescueReturnKind kind)
    {
        // Both were created after the drop and mean the same, so only their age separates them; the older one has the
        // higher id, so an order by id alone picks the wrong one.
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var state = kind == RescueReturnKind.Returned ? ConversationState.Active : ConversationState.WrapUp;
        Action<Conversation>? configure = kind switch
        {
            RescueReturnKind.Returned => null,
            RescueReturnKind.Pending => OrdinaryDrop,
            _ => TakenDrop,
        };
        await SeedAsync(store, NewConversation(
            contact, state, createdAt: Dropped + TimeSpan.FromSeconds(10), configure: configure, id: "conv-z-older"));
        var newest = await SeedAsync(store, NewConversation(
            contact, state, createdAt: Dropped + TimeSpan.FromSeconds(20), configure: configure, id: "conv-a-newer"));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newest.ConversationId, kind));
    }

    // rescue-callback-follow-ups task 1.2 (design D1, D2): the drop instant and the rescue's own markers decide what
    // another conversation of the contact means. The original of SeedChainAsync dropped at <Dropped>.
    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOnlyOtherIsAStuckOriginalOfTheContact()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped - TimeSpan.FromHours(1), configure: StuckOriginal));

        (await FindAsync(store, contact, original)).Should().BeNull(
            "an older escalated rescue waits for a supervisor; nobody serves the customer in it");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOnlyOtherIsAWrapUpCreatedBeforeTheDrop()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped - TimeSpan.FromHours(1)));

        (await FindAsync(store, contact, original)).Should().BeNull("the wrap-up of a call before the drop is not a return");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOnlyOtherWasOpenedBeforeTheDrop()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Active, ChannelType.WhatsApp, createdAt: Dropped - TimeSpan.FromHours(1)));

        (await FindAsync(store, contact, original)).Should().BeNull("a chat thread open since before the drop is not a return");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOnlyOtherIsAQueuedRescueRowOfAnotherDrop()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Queued, createdAt: Dropped + TimeSpan.FromSeconds(30), rescuedFrom: "another-original"));

        (await FindAsync(store, contact, original)).Should().BeNull("no agent took that rescue call, so nobody serves the customer in it");
    }

    // Verify P3-5: a person can close a newer drop before the rescue takes it, so until the take it decides nothing for good.
    // The bridge always writes agentLegAbnormal; a pending row without it is undecided too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnPending_WhenANewerAbnormalDropOfTheContactIsPending(bool legKeyPresent)
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: c =>
            {
                AbnormalDrop(c);
                if (!legKeyPresent)
                    c.RemoveMetadata(CallbackRescueKeys.AgentLegAbnormal);
            }));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Pending));
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnPending_WhenTheOnlyOtherIsAnOrdinaryWrapUpCreatedAfterTheDropStillInItsGrace()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: OrdinaryDrop));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Pending));
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnSuperseded_WhenTheOnlyOtherIsAnOrdinaryWrapUpCreatedAfterTheDropThatTheRescueTook()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: static c =>
            {
                OrdinaryDrop(c);
                c.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
            }));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Superseded),
            "the take keeps the pending mark, and a taken row is rescue-owned");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnSuperseded_WhenTheOnlyOtherIsAStuckOriginalCreatedAfterTheDrop()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: StuckOriginal));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Superseded));
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnSuperseded_WhenANewerTakenOriginalIsResolvedAndItsRescueRowIsQueued()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, ConversationState.Resolved, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: static c =>
            {
                c.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
                c.SetMetadata(CallbackRescueKeys.Enqueued, "true");
                c.SetMetadata("agentLegAbnormal", "true");
            }));
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Queued, createdAt: Dropped + TimeSpan.FromMinutes(2), rescuedFrom: newer.ConversationId.Value));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Superseded),
            "the newer rescue was answered and its customer waits in the queue");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnSuperseded_WhenANewerStuckOriginalIsClosed()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, ConversationState.Closed, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: StuckOriginal));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Superseded),
            "a supervisor closed the newer drop");
    }

    [Theory]
    [InlineData(ConversationState.WrapUp)]
    [InlineData(ConversationState.Closed)]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnSuperseded_WhenANewerStuckOriginalWasNeverMarkedTaken(ConversationState state)
    {
        // As v2.45.0 escalates a drop: that image has no callbackRescueTaken mark.
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var newer = await SeedAsync(store, NewConversation(
            contact, state, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: static c =>
            {
                StuckOriginal(c);
                c.RemoveMetadata(CallbackRescueKeys.CallbackRescueTaken);
            }));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(newer.ConversationId, RescueReturnKind.Superseded),
            "an escalated drop is rescue-owned, whichever image escalated it");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenAnAgentTookARescueRowOfThisChain()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Active, createdAt: Dropped + TimeSpan.FromMinutes(2), rescuedFrom: original.ConversationId.Value));

        (await FindAsync(store, contact, original)).Should().BeNull("that conversation is this rescue's own call, not a return");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOriginalWasCreatedAtItsOwnDropInstant(bool taken)
    {
        // The creation time alone does not leave the original out: only its id does.
        var store = await NewStoreAsync();
        var contact = EntityId.From($"contact-{Guid.NewGuid():N}");
        var original = await SeedAsync(store, NewConversation(contact, ConversationState.WrapUp, createdAt: Dropped, configure: c =>
        {
            AbnormalDrop(c);
            if (taken)
                c.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
        }));

        (await FindAsync(store, contact, original)).Should().BeNull("an original never decides its own rescue");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenANewerAbnormalDropWasResolvedBeforeTheTake()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Resolved, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: AbnormalDrop));

        (await FindAsync(store, contact, original)).Should().BeNull("nobody rescued that drop");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnReturned_WhenAWrapUpCreatedAfterTheDropIsOrdinaryAndDecided()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var returned = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: static c =>
            {
                c.SetMetadata("agentLegAbnormal", "false");
                c.SetMetadata(CallbackRescueKeys.EvalSince, (Dropped + TimeSpan.FromMinutes(1)).ToString("O", CultureInfo.InvariantCulture));
            }));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(returned.ConversationId, RescueReturnKind.Returned),
            "the customer called back and was served; its rescue mark is cleared");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnReturned_WhenTheOtherWasCreatedAtTheDropInstant()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        var other = await SeedAsync(store, NewConversation(contact, ConversationState.Active, createdAt: Dropped));

        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(other.ConversationId, RescueReturnKind.Returned));
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenTheOnlyOtherIsAnOfferedRescueRowOfAnotherDrop()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Offered, createdAt: Dropped + TimeSpan.FromSeconds(30), rescuedFrom: "another-original"));

        (await FindAsync(store, contact, original)).Should().BeNull("no agent took that rescue call yet");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldReturnNull_WhenANewerOrdinaryWrapUpWasResolvedInItsGrace()
    {
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);
        await SeedAsync(store, NewConversation(
            contact, ConversationState.Resolved, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: OrdinaryDrop));

        (await FindAsync(store, contact, original)).Should().BeNull("a resolved wrap-up is not waiting for a decision");
    }

    [Fact]
    public async Task FindOpenOutsideRescueChainAsync_ShouldPreferReturnedThenPendingThenSuperseded_WhenTheContactHasEveryKind()
    {
        // Seeded so that the newest is the weakest kind: creation time alone would pick the wrong one.
        var store = await NewStoreAsync();
        var (contact, original) = await SeedChainAsync(store);

        var superseding = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(30), configure: TakenDrop));
        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(superseding.ConversationId, RescueReturnKind.Superseded));

        var pending = await SeedAsync(store, NewConversation(
            contact, ConversationState.WrapUp, createdAt: Dropped + TimeSpan.FromSeconds(20), configure: OrdinaryDrop));
        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(pending.ConversationId, RescueReturnKind.Pending));

        var returned = await SeedAsync(store, NewConversation(
            contact, ConversationState.Active, createdAt: Dropped + TimeSpan.FromSeconds(10)));
        (await FindAsync(store, contact, original)).Should().Be(new RescueReturnLookup(returned.ConversationId, RescueReturnKind.Returned));
    }
}
