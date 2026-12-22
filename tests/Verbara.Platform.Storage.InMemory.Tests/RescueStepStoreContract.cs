using System.Globalization;
using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.6 (design D11), run against every store:
/// <see cref="IConversationStore.TryApplyRescueStepAsync"/> applies a rescue step only when the stored original is the
/// tenant's, still <c>WrapUp</c> and matches every predicate of the expectation (rescue ownership, not yet taken, action
/// id, dial state and, when given, attempts, an absent <c>callbackAttempts</c> read as 0); a refused step writes nothing;
/// a won step patches only the keys it names and moves the state and its clocks only on a terminal step.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests, where the race tests with separately loaded entities live.</remarks>
public abstract class RescueStepStoreContract
{
    protected static readonly DateTimeOffset Dropped = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 1, 0, TimeSpan.Zero);
    public static readonly TenantId Tenant = new("t-rescue-step");
    private static readonly TenantId OtherTenant = new("t-rescue-step-other");

    /// <summary>A new, empty store.</summary>
    protected abstract Task<IConversationStore> NewStoreAsync();

    /// <summary>A voice original in <c>WrapUp</c> the bridge parked for the rescue, with <paramref name="metadata"/> on top.</summary>
    public static Conversation NewOriginal(
        IReadOnlyDictionary<string, string>? metadata = null, ConversationState state = ConversationState.WrapUp)
    {
        var conversation = new Conversation
        {
            ConversationId = EntityId.From($"orig-{Guid.NewGuid():N}"),
            TenantId = Tenant,
            ContactId = EntityId.From($"contact-{Guid.NewGuid():N}"),
            Channel = ChannelType.Voice,
            State = state,
            Owner = ConversationOwner.ForAgent(EntityId.From("agent-gone")),
            CreatedAt = Dropped.AddMinutes(-5),
            UpdatedAt = Dropped,
        };
        conversation.SetMetadata(CallbackRescueKeys.PendingCallbackEval, "true");
        conversation.SetMetadata("callbackEvalSince", Dropped.ToString("O", CultureInfo.InvariantCulture));
        conversation.SetMetadata("callbackNumber", "+15550100");
        foreach (var (key, value) in metadata ?? new Dictionary<string, string>())
            conversation.SetMetadata(key, value);
        return conversation;
    }

    /// <summary>The persist step of design D2 for attempt 1, action <paramref name="actionId"/>.</summary>
    public static RescueStepChange PersistChange(string actionId, int attempt) => new()
    {
        Set = new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = attempt.ToString(CultureInfo.InvariantCulture),
            [CallbackRescueKeys.DialRescueId] = actionId["rescue-".Length..],
            [CallbackRescueKeys.DialActionId] = actionId,
            [CallbackRescueKeys.DialAttempt] = attempt.ToString(CultureInfo.InvariantCulture),
            [CallbackRescueKeys.DialStartedAt] = Now.ToString("O", CultureInfo.InvariantCulture),
            [CallbackRescueKeys.DialDeadline] = Now.AddSeconds(62).ToString("O", CultureInfo.InvariantCulture),
            [CallbackRescueKeys.DialState] = "sending",
        },
    };

    /// <summary>The expectation a processor derives from the original it loaded: what it read is what it expects.</summary>
    public static RescueStepExpectation ExpectationFrom(Conversation loaded, bool withAttempts)
    {
        string Read(string key, string absent) => loaded.Metadata.TryGetValue(key, out var v) ? v : absent;
        return new RescueStepExpectation
        {
            Ownership = RescueOwnership.Pending,
            DialActionId = Read(CallbackRescueKeys.DialActionId, string.Empty),
            DialStates = [Read(CallbackRescueKeys.DialState, string.Empty)],
            Attempts = withAttempts
                ? int.Parse(Read(CallbackRescueKeys.CallbackAttempts, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture)
                : null,
        };
    }

    private static RescueStepChange MarkerChange() => new()
    {
        Set = new Dictionary<string, string> { ["callbackProbe"] = "written" },
    };

    private static Dictionary<string, string> Snapshot(Conversation c) => c.Metadata.ToDictionary(kv => kv.Key, kv => kv.Value);

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldWinTheFirstPersist_WhenTheOriginalHasNoCallbackAttemptsKey()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal();
        await store.SaveAsync(original, CancellationToken.None);

        var won = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId, RescueStepExpectation.PendingWithNoAttemptInFlight(attempts: 0),
            PersistChange("rescue-r1", 1), CancellationToken.None);

        won.Should().BeTrue("an absent callbackAttempts key is read as 0, so expected 0 matches it");
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be("1");
        row.Metadata[CallbackRescueKeys.DialActionId].Should().Be("rescue-r1");
        row.Metadata[CallbackRescueKeys.DialState].Should().Be("sending");
        row.Metadata[CallbackRescueKeys.PendingCallbackEval].Should().Be("true", "a key the change does not name is kept");
        row.State.Should().Be(ConversationState.WrapUp);
        row.UpdatedAt.Should().Be(Dropped, "a non-terminal step never moves updated_at (design D10 relies on it)");
        row.ClosedAt.Should().BeNull();
    }

    /// <summary>Each predicate of the step, broken on its own.</summary>
    public enum Mismatch
    {
        OtherTenant,
        MissingConversation,
        NotWrapUp,
        PendingMarkerAbsent,
        PendingButStuck,
        StuckExpectedButNotStuck,
        AlreadyTaken,
        ActionIdDiffers,
        ActionIdExpectedButNoneInFlight,
        DialStateDiffers,
        AttemptsDiffer,
        AttemptsZeroExpectedButOneStored,
    }

    [Theory]
    [InlineData(Mismatch.OtherTenant)]
    [InlineData(Mismatch.MissingConversation)]
    [InlineData(Mismatch.NotWrapUp)]
    [InlineData(Mismatch.PendingMarkerAbsent)]
    [InlineData(Mismatch.PendingButStuck)]
    [InlineData(Mismatch.StuckExpectedButNotStuck)]
    [InlineData(Mismatch.AlreadyTaken)]
    [InlineData(Mismatch.ActionIdDiffers)]
    [InlineData(Mismatch.ActionIdExpectedButNoneInFlight)]
    [InlineData(Mismatch.DialStateDiffers)]
    [InlineData(Mismatch.AttemptsDiffer)]
    [InlineData(Mismatch.AttemptsZeroExpectedButOneStored)]
    public async Task TryApplyRescueStepAsync_ShouldRefuseAndWriteNothing_WhenOnePredicateDoesNotHold(Mismatch mismatch)
    {
        var store = await NewStoreAsync();
        var inFlight = new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = "1",
            [CallbackRescueKeys.DialActionId] = "rescue-r1",
            [CallbackRescueKeys.DialState] = "accepted",
        };
        // The step every case starts from, and holds on the stored row unless the case breaks one predicate.
        var expected = new RescueStepExpectation
        {
            Ownership = RescueOwnership.Pending,
            NotTaken = false,
            DialActionId = "rescue-r1",
            DialStates = ["sending", "accepted", "uncertain"],
            Attempts = 1,
        };
        var tenant = Tenant;
        var stored = inFlight;
        var state = ConversationState.WrapUp;
        switch (mismatch)
        {
            case Mismatch.OtherTenant: tenant = OtherTenant; break;
            case Mismatch.NotWrapUp: state = ConversationState.Closed; break;
            case Mismatch.PendingMarkerAbsent: stored = new(inFlight) { [CallbackRescueKeys.PendingCallbackEval] = "false" }; break;
            case Mismatch.PendingButStuck: stored = new(inFlight) { [CallbackRescueKeys.CallbackStuck] = "true" }; break;
            case Mismatch.StuckExpectedButNotStuck: expected = expected with { Ownership = RescueOwnership.Stuck }; break;
            case Mismatch.AlreadyTaken:
                stored = new(inFlight) { [CallbackRescueKeys.CallbackRescueTaken] = "true" };
                expected = expected with { NotTaken = true };
                break;
            case Mismatch.ActionIdDiffers: expected = expected with { DialActionId = "rescue-r0" }; break;
            case Mismatch.ActionIdExpectedButNoneInFlight:
                stored = new() { [CallbackRescueKeys.CallbackAttempts] = "1" };
                expected = expected with { DialStates = [string.Empty] };
                break;
            case Mismatch.DialStateDiffers: expected = expected with { DialStates = ["sending"] }; break;
            case Mismatch.AttemptsDiffer: expected = expected with { Attempts = 2 }; break;
            case Mismatch.AttemptsZeroExpectedButOneStored: expected = expected with { Attempts = 0 }; break;
        }

        var original = NewOriginal(stored, state);
        await store.SaveAsync(original, CancellationToken.None);
        var before = Snapshot((await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!);
        var id = mismatch == Mismatch.MissingConversation ? EntityId.From("orig-missing") : original.ConversationId;

        var won = await store.TryApplyRescueStepAsync(tenant, id, expected, MarkerChange(), CancellationToken.None);

        won.Should().BeFalse($"the {mismatch} predicate does not hold on the stored row");
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        Snapshot(row).Should().BeEquivalentTo(before, "a refused step writes nothing");
        row.Metadata.Should().NotContainKey("callbackProbe");
        row.State.Should().Be(state);
        row.UpdatedAt.Should().Be(Dropped);
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldApplyTheSameStep_WhenNoPredicateIsBroken()
    {
        // The positive twin of the mismatch theory: its base expectation does match, so each refusal there is the
        // one predicate the case broke.
        var store = await NewStoreAsync();
        var original = NewOriginal(new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = "1",
            [CallbackRescueKeys.DialActionId] = "rescue-r1",
            [CallbackRescueKeys.DialState] = "accepted",
        });
        await store.SaveAsync(original, CancellationToken.None);

        var won = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId,
            new RescueStepExpectation
            {
                Ownership = RescueOwnership.Pending,
                NotTaken = true,
                DialActionId = "rescue-r1",
                DialStates = ["sending", "accepted", "uncertain"],
                Attempts = 1,
            },
            MarkerChange(), CancellationToken.None);

        won.Should().BeTrue();
        (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!
            .Metadata["callbackProbe"].Should().Be("written");
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldWinTheTakeOnce_WhenTwoSweepsTakeTheSameOriginal()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal();
        await store.SaveAsync(original, CancellationToken.None);
        var take = RescueStepExpectation.PendingWithNoAttemptInFlight() with { NotTaken = true };
        var change = new RescueStepChange
        {
            Set = new Dictionary<string, string> { [CallbackRescueKeys.CallbackRescueTaken] = "true" },
        };

        var first = await store.TryApplyRescueStepAsync(Tenant, original.ConversationId, take, change, CancellationToken.None);
        var second = await store.TryApplyRescueStepAsync(Tenant, original.ConversationId, take, change, CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse("the original is already taken (design D10's take step happens once)");
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldRearmAStuckOriginal_WhenStuckIsExpected()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal(new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackStuck] = "true",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
            [CallbackRescueKeys.CallbackAttempts] = "3",
            [CallbackRescueKeys.NextAttemptAt] = Now.ToString("O", CultureInfo.InvariantCulture),
        });
        original.RemoveMetadata(CallbackRescueKeys.PendingCallbackEval);
        await store.SaveAsync(original, CancellationToken.None);
        var rearm = new RescueStepChange
        {
            Remove = [CallbackRescueKeys.CallbackStuck, CallbackRescueKeys.NextAttemptAt],
            Set = new Dictionary<string, string>
            {
                [CallbackRescueKeys.PendingCallbackEval] = "true",
                [CallbackRescueKeys.CallbackAttempts] = "0",
            },
        };
        var stuck = new RescueStepExpectation { Ownership = RescueOwnership.Stuck, DialActionId = string.Empty, DialStates = [string.Empty] };

        var won = await store.TryApplyRescueStepAsync(Tenant, original.ConversationId, stuck, rearm, CancellationToken.None);
        var again = await store.TryApplyRescueStepAsync(Tenant, original.ConversationId, stuck, rearm, CancellationToken.None);

        won.Should().BeTrue();
        again.Should().BeFalse("a second re-arm finds the original no longer stuck");
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.Metadata.Should().NotContainKey(CallbackRescueKeys.CallbackStuck);
        row.Metadata.Should().NotContainKey(CallbackRescueKeys.NextAttemptAt);
        row.Metadata[CallbackRescueKeys.PendingCallbackEval].Should().Be("true");
        row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be("0");
        row.Metadata[CallbackRescueKeys.CallbackRescueTaken].Should().Be("true", "the re-arm keeps the take (design D11)");
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldKeepANonRescueKey_WhenAnotherWriterAddedItAfterTheLoad()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal();
        await store.SaveAsync(original, CancellationToken.None);

        // The processor loads and decides from what it read...
        var loaded = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        var expected = ExpectationFrom(loaded, withAttempts: true);

        // ...another writer adds a key the rescue does not own (a separate load, a whole-row save)...
        var other = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        other.SetMetadata("csatSurveySent", "true");
        await store.SaveAsync(other, CancellationToken.None);

        // ...and the step patches only its own keys.
        var won = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId, expected, PersistChange("rescue-r1", 1), CancellationToken.None);

        won.Should().BeTrue();
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.Metadata["csatSurveySent"].Should().Be("true", "the step never writes back a stale copy of other metadata");
        row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be("1");
        row.Metadata["callbackNumber"].Should().Be("+15550100");
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldRemoveThenSetKeys_WhenTheChangeNamesBoth()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal(new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = "1",
            [CallbackRescueKeys.DialActionId] = "rescue-r1",
            [CallbackRescueKeys.DialRescueId] = "r1",
            [CallbackRescueKeys.DialState] = "sending",
        });
        await store.SaveAsync(original, CancellationToken.None);

        // The unsent step of design D2: the record cleared, the attempt refunded.
        var won = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId,
            new RescueStepExpectation
            {
                Ownership = RescueOwnership.Pending, DialActionId = "rescue-r1", DialStates = ["sending"],
            },
            new RescueStepChange
            {
                Remove = [CallbackRescueKeys.DialActionId, CallbackRescueKeys.DialRescueId, CallbackRescueKeys.DialState],
                Set = new Dictionary<string, string> { [CallbackRescueKeys.CallbackAttempts] = "0" },
            },
            CancellationToken.None);

        won.Should().BeTrue();
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.Metadata.Should().NotContainKeys(CallbackRescueKeys.DialActionId, CallbackRescueKeys.DialRescueId, CallbackRescueKeys.DialState);
        row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be("0");
        row.Metadata[CallbackRescueKeys.PendingCallbackEval].Should().Be("true");
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldResolveAndStampUpdatedAtOnly_WhenTheStepIsTerminalResolved()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal(new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = "1",
            [CallbackRescueKeys.DialActionId] = "rescue-r1",
            [CallbackRescueKeys.DialState] = "accepted",
        });
        await store.SaveAsync(original, CancellationToken.None);

        var won = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId,
            new RescueStepExpectation
            {
                Ownership = RescueOwnership.Pending, DialActionId = "rescue-r1", DialStates = ["sending", "accepted", "uncertain"],
            },
            new RescueStepChange
            {
                Remove = [CallbackRescueKeys.PendingCallbackEval, CallbackRescueKeys.DialActionId, CallbackRescueKeys.DialState],
                Set = new Dictionary<string, string> { ["callbackEnqueued"] = "true" },
                NewState = ConversationState.Resolved,
                At = Now,
            },
            CancellationToken.None);

        won.Should().BeTrue();
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.State.Should().Be(ConversationState.Resolved);
        row.UpdatedAt.Should().Be(Now);
        row.ClosedAt.Should().BeNull("Resolved is not terminal");
        row.Metadata["callbackEnqueued"].Should().Be("true");
        row.Metadata.Should().NotContainKey(CallbackRescueKeys.PendingCallbackEval);
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldStampClosedAt_WhenTheStepClosesTheOriginal()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal();
        await store.SaveAsync(original, CancellationToken.None);

        var won = await store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId, RescueStepExpectation.PendingWithNoAttemptInFlight(),
            new RescueStepChange { NewState = ConversationState.Closed, At = Now }, CancellationToken.None);

        won.Should().BeTrue();
        var row = (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!;
        row.State.Should().Be(ConversationState.Closed);
        row.ClosedAt.Should().Be(Now);
        row.UpdatedAt.Should().Be(Now);
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldThrow_WhenTheChangeMovesToAStateWrapUpCannotReach()
    {
        var store = await NewStoreAsync();
        var original = NewOriginal();
        await store.SaveAsync(original, CancellationToken.None);

        var act = () => store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId, RescueStepExpectation.PendingWithNoAttemptInFlight(),
            new RescueStepChange { NewState = ConversationState.Active, At = Now }, CancellationToken.None);
        var noInstant = () => store.TryApplyRescueStepAsync(
            Tenant, original.ConversationId, RescueStepExpectation.PendingWithNoAttemptInFlight(),
            new RescueStepChange { NewState = ConversationState.Resolved }, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        await noInstant.Should().ThrowAsync<ArgumentException>();
        (await store.GetByIdAsync(Tenant, original.ConversationId, CancellationToken.None))!
            .State.Should().Be(ConversationState.WrapUp);
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldThrow_WhenTheExpectationNamesNoDialState()
    {
        var store = await NewStoreAsync();

        var act = () => store.TryApplyRescueStepAsync(
            Tenant, EntityId.From("orig-any"),
            new RescueStepExpectation { Ownership = RescueOwnership.Pending, DialActionId = string.Empty, DialStates = [] },
            new RescueStepChange(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldLetOneOfTheOutcomeAndTheDeadlineWin_WhenBothReadTheSameAttempt()
    {
        // The observer and the deadline sweep both read attempt rescue-r1 in flight; whichever applies first wins and the
        // other's step, with the same expectation, finds the record gone.
        var store = await NewStoreAsync();
        var original = NewOriginal(new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackAttempts] = "1",
            [CallbackRescueKeys.DialActionId] = "rescue-r1",
            [CallbackRescueKeys.DialState] = "accepted",
        });
        await store.SaveAsync(original, CancellationToken.None);
        var inFlight = new RescueStepExpectation
        {
            Ownership = RescueOwnership.Pending, DialActionId = "rescue-r1", DialStates = ["sending", "accepted", "uncertain"],
        };
        var clearRecord = new RescueStepChange
        {
            Remove = [CallbackRescueKeys.DialActionId, CallbackRescueKeys.DialState],
            Set = new Dictionary<string, string> { [CallbackRescueKeys.NextAttemptAt] = Now.ToString("O", CultureInfo.InvariantCulture) },
        };

        var observer = await store.TryApplyRescueStepAsync(Tenant, original.ConversationId, inFlight, clearRecord, CancellationToken.None);
        var sweep = await store.TryApplyRescueStepAsync(Tenant, original.ConversationId, inFlight, clearRecord, CancellationToken.None);

        observer.Should().BeTrue();
        sweep.Should().BeFalse("the record the sweep read is gone");
    }
}
