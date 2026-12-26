using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.7 (design D10), run against every store. Two predicates over the
/// rescue keys: <i>under rescue evaluation or ownership</i> (<c>pendingCallbackEval</c> or <c>callbackStuck</c>) keeps
/// an original out of the wrap-up timeout's list and its close (<see cref="IConversationStore.ListExpiredWrapUpAsync"/>,
/// <see cref="IConversationStore.TryTimeoutCloseWrapUpAsync"/>), while the human close
/// (<see cref="IConversationStore.TryConditionalCloseWrapUpAsync"/>) still closes it; <i>taken by the rescue</i>
/// (<c>callbackRescueTaken</c> or <c>callbackStuck</c>) keeps it out of the former agent's
/// <see cref="IConversationStore.CountActiveWorkAsync"/>, and nothing else does.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class WrapUpOwnershipStoreContract
{
    private static readonly DateTimeOffset Dropped = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    // The wrap-up timeout (120 s) measured from the drop's UpdatedAt, plus one sweep.
    private static readonly DateTimeOffset Now = Dropped.AddSeconds(125);
    private static readonly DateTimeOffset IdleBefore = Now.AddSeconds(-120);

    private static readonly TenantId Tenant = new("t-wrapup-ownership");
    private static readonly TenantId OtherTenant = new("t-wrapup-ownership-other");
    private static readonly EntityId Agent = EntityId.From("agent-former");

    /// <summary>A new, empty store.</summary>
    protected abstract Task<IConversationStore> NewStoreAsync();

    /// <summary>The rescue phases of an original, as the metadata the bridge and the worker leave on it.</summary>
    public enum Phase
    {
        /// <summary>No rescue key: an ordinary wrap-up, or one whose marker the worker cleared as unworthy.</summary>
        Ordinary,

        /// <summary>An answered call with a clean agent leg, inside the grace (<c>agentLegAbnormal = false</c>).</summary>
        UnderEvaluationCleanLeg,

        /// <summary>A worthy drop not yet taken (<c>agentLegAbnormal = true</c>, before the worker's first sweep).</summary>
        PendingNotTaken,

        /// <summary>A pending original the worker took (design D10's take step).</summary>
        PendingTaken,

        /// <summary>An original escalated to the supervisor.</summary>
        Stuck,

        /// <summary>A stuck original re-armed by a supervisor: pending again, still taken.</summary>
        Rearmed,
    }

    private static Dictionary<string, string> MetadataOf(Phase phase) => phase switch
    {
        Phase.Ordinary => [],
        Phase.UnderEvaluationCleanLeg => new()
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            ["agentLegAbnormal"] = "false",
        },
        Phase.PendingNotTaken => new()
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            ["agentLegAbnormal"] = "true",
        },
        Phase.PendingTaken => new()
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            ["agentLegAbnormal"] = "true",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
            [CallbackRescueKeys.CallbackAttempts] = "1",
        },
        Phase.Stuck => new()
        {
            ["agentLegAbnormal"] = "true",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
            [CallbackRescueKeys.CallbackStuck] = "true",
        },
        Phase.Rearmed => new()
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            ["agentLegAbnormal"] = "true",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
        },
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null),
    };

    private static Conversation NewWrapUp(
        Phase phase,
        TenantId? tenant = null,
        DateTimeOffset? updatedAt = null,
        DateTimeOffset? createdAt = null,
        ConversationState state = ConversationState.WrapUp)
    {
        var conversation = new Conversation
        {
            ConversationId = EntityId.From($"wrap-{Guid.NewGuid():N}"),
            TenantId = tenant ?? Tenant,
            ContactId = EntityId.From($"contact-{Guid.NewGuid():N}"),
            Channel = ChannelType.Voice,
            State = state,
            Owner = ConversationOwner.ForAgent(Agent),
            CreatedAt = createdAt ?? Dropped.AddMinutes(-5),
            UpdatedAt = updatedAt ?? Dropped,
        };
        foreach (var (key, value) in MetadataOf(phase))
            conversation.SetMetadata(key, value);
        return conversation;
    }

    private static async Task<Conversation> SaveAsync(IConversationStore store, Conversation conversation)
    {
        await store.SaveAsync(conversation, CancellationToken.None);
        return conversation;
    }

    // ─── ListExpiredWrapUpAsync ──────────────────────────────────────────────

    [Theory]
    [InlineData(Phase.UnderEvaluationCleanLeg)]
    [InlineData(Phase.PendingNotTaken)]
    [InlineData(Phase.PendingTaken)]
    [InlineData(Phase.Stuck)]
    [InlineData(Phase.Rearmed)]
    public async Task ListExpiredWrapUpAsync_ShouldNotListTheOriginal_WhenItIsUnderRescueEvaluationOrOwnership(Phase phase)
    {
        var store = await NewStoreAsync();
        var original = await SaveAsync(store, NewWrapUp(phase));

        var listed = await store.ListExpiredWrapUpAsync(Tenant, IdleBefore, 100, CancellationToken.None);

        listed.Select(c => c.ConversationId).Should().NotContain(original.ConversationId,
            "the rescue or the supervisor decides the end of an original it evaluates or owns (design D10)");
    }

    [Fact]
    public async Task ListExpiredWrapUpAsync_ShouldListOnlyTheTenantsExpiredOrdinaryWrapUps_WhenOthersAreNotExpiredOrNotWrapUp()
    {
        var store = await NewStoreAsync();
        var expired = await SaveAsync(store, NewWrapUp(Phase.Ordinary));
        var noUpdatedAt = NewWrapUp(Phase.Ordinary, createdAt: Dropped);
        noUpdatedAt.UpdatedAt = null;
        await SaveAsync(store, noUpdatedAt);
        var fresh = await SaveAsync(store, NewWrapUp(Phase.Ordinary, updatedAt: IdleBefore.AddSeconds(1)));
        var atTheCutoff = await SaveAsync(store, NewWrapUp(Phase.Ordinary, updatedAt: IdleBefore));
        var active = await SaveAsync(store, NewWrapUp(Phase.Ordinary, state: ConversationState.Active));
        var otherTenant = await SaveAsync(store, NewWrapUp(Phase.Ordinary, tenant: OtherTenant));

        var listed = (await store.ListExpiredWrapUpAsync(Tenant, IdleBefore, 100, CancellationToken.None))
            .Select(c => c.ConversationId).ToList();

        listed.Should().BeEquivalentTo(
            [expired.ConversationId, noUpdatedAt.ConversationId],
            "an ordinary wrap-up idle since before the cutoff is listed, its UpdatedAt or else its CreatedAt being the clock");
        listed.Should().NotContain([fresh.ConversationId, atTheCutoff.ConversationId, active.ConversationId, otherTenant.ConversationId]);
    }

    [Fact]
    public async Task ListExpiredWrapUpAsync_ShouldStillListAnOrdinaryExpiredWrapUp_WhenTheTenantHolds101StuckOriginalsCreatedBeforeIt()
    {
        var store = await NewStoreAsync();
        for (var i = 0; i < 101; i++)
            await SaveAsync(store, NewWrapUp(Phase.Stuck, createdAt: Dropped.AddHours(-3).AddSeconds(i)));
        var ordinary = await SaveAsync(store, NewWrapUp(Phase.Ordinary, createdAt: Dropped.AddMinutes(-1)));

        var listed = await store.ListExpiredWrapUpAsync(Tenant, IdleBefore, 100, CancellationToken.None);

        listed.Select(c => c.ConversationId).Should().Equal(
            [ordinary.ConversationId],
            "the exclusion is in the query, so 101 older stuck originals take no place in the limit of 100");
    }

    // ─── TryTimeoutCloseWrapUpAsync / TryConditionalCloseWrapUpAsync ─────────

    [Theory]
    [InlineData(Phase.UnderEvaluationCleanLeg)]
    [InlineData(Phase.PendingNotTaken)]
    [InlineData(Phase.PendingTaken)]
    [InlineData(Phase.Stuck)]
    [InlineData(Phase.Rearmed)]
    public async Task TryTimeoutCloseWrapUpAsync_ShouldRefuseAndWriteNothing_WhenTheOriginalIsUnderRescueEvaluationOrOwnership(Phase phase)
    {
        var store = await NewStoreAsync();
        var original = await SaveAsync(store, NewWrapUp(phase));

        var closed = await store.TryTimeoutCloseWrapUpAsync(Tenant, original.ConversationId, Now, CancellationToken.None);

        closed.Should().BeFalse("the wrap-up timeout never closes an original the rescue evaluates or owns (design D10)");
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.State.Should().Be(ConversationState.WrapUp);
        row.UpdatedAt.Should().Be(Dropped);
        row.ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task TryTimeoutCloseWrapUpAsync_ShouldCloseAndStampTheClocks_WhenTheWrapUpIsOrdinary()
    {
        var store = await NewStoreAsync();
        var ordinary = await SaveAsync(store, NewWrapUp(Phase.Ordinary));

        var closed = await store.TryTimeoutCloseWrapUpAsync(Tenant, ordinary.ConversationId, Now, CancellationToken.None);

        closed.Should().BeTrue();
        var row = (await store.GetByIdAsync(Tenant, ordinary.ConversationId, CancellationToken.None))!;
        row.State.Should().Be(ConversationState.Closed);
        row.UpdatedAt.Should().Be(Now);
        row.ClosedAt.Should().Be(Now);
        (await store.TryTimeoutCloseWrapUpAsync(Tenant, ordinary.ConversationId, Now, CancellationToken.None))
            .Should().BeFalse("a row that left WrapUp is closed once");
    }

    [Fact]
    public async Task TryTimeoutCloseWrapUpAsync_ShouldRefuse_WhenTheConversationIsMissingOrOfAnotherTenant()
    {
        var store = await NewStoreAsync();
        var otherTenants = await SaveAsync(store, NewWrapUp(Phase.Ordinary, tenant: OtherTenant));

        (await store.TryTimeoutCloseWrapUpAsync(Tenant, EntityId.From("wrap-missing"), Now, CancellationToken.None)).Should().BeFalse();
        (await store.TryTimeoutCloseWrapUpAsync(Tenant, otherTenants.ConversationId, Now, CancellationToken.None)).Should().BeFalse();
        (await store.GetByIdAsync(OtherTenant, otherTenants.ConversationId, CancellationToken.None))!.State
            .Should().Be(ConversationState.WrapUp);
    }

    [Theory]
    [InlineData(Phase.PendingTaken)]
    [InlineData(Phase.Stuck)]
    public async Task TryConditionalCloseWrapUpAsync_ShouldCloseTheOriginalAndMakeEveryLaterRescueStepLose_WhenAHumanClosesIt(Phase phase)
    {
        var store = await NewStoreAsync();
        var original = await SaveAsync(store, NewWrapUp(phase));

        var closed = await store.TryConditionalCloseWrapUpAsync(Tenant, original.ConversationId, Now, CancellationToken.None);

        closed.Should().BeTrue("the human close is unchanged and closes a rescue-owned original (design D10)");
        var before = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        before.State.Should().Be(ConversationState.Closed);
        var metadataBefore = before.Metadata.ToDictionary(kv => kv.Key, kv => kv.Value);

        var step = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId,
            phase == Phase.Stuck
                ? new RescueStepExpectation { Ownership = RescueOwnership.Stuck, DialActionId = string.Empty, DialStates = [string.Empty] }
                : RescueStepExpectation.PendingWithNoAttemptInFlight(attempts: 1),
            new RescueStepChange { Set = new Dictionary<string, string> { [CallbackRescueKeys.DialActionId] = "rescue-late" } },
            CancellationToken.None);

        step.Should().BeFalse("the original left WrapUp, so a later rescue transition loses (design D11)");
        var after = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        after.State.Should().Be(ConversationState.Closed);
        after.Metadata.Should().BeEquivalentTo(metadataBefore);
    }

    // ─── CountActiveWorkAsync ────────────────────────────────────────────────

    [Theory]
    [InlineData(Phase.Ordinary, 1)]
    [InlineData(Phase.UnderEvaluationCleanLeg, 1)]
    [InlineData(Phase.PendingNotTaken, 1)]
    [InlineData(Phase.PendingTaken, 0)]
    [InlineData(Phase.Stuck, 0)]
    [InlineData(Phase.Rearmed, 0)]
    public async Task CountActiveWorkAsync_ShouldCountTheWrapUpUnlessTheRescueTookIt_WhenTheFormerAgentOwnsIt(Phase phase, int expected)
    {
        var store = await NewStoreAsync();
        await SaveAsync(store, NewWrapUp(phase));

        var count = await store.CountActiveWorkAsync(Tenant, Agent, CancellationToken.None);

        count.Should().Be(expected,
            "only a WrapUp original taken by the rescue (callbackRescueTaken or callbackStuck) leaves the agent's work; " +
            "pendingCallbackEval alone, which every answered call carries for the grace, never does (design D10)");
    }

    [Fact]
    public async Task CountActiveWorkAsync_ShouldStillCountALiveConversation_WhenItCarriesARescueKey()
    {
        var store = await NewStoreAsync();
        await SaveAsync(store, NewWrapUp(Phase.Stuck, state: ConversationState.Active));
        await SaveAsync(store, NewWrapUp(Phase.PendingTaken, state: ConversationState.OnHold));

        var count = await store.CountActiveWorkAsync(Tenant, Agent, CancellationToken.None);

        count.Should().Be(2, "the exclusion is scoped to WrapUp: a conversation with a live customer is always work");
    }
}
