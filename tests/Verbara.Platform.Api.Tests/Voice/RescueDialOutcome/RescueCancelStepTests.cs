using System.Globalization;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups tasks 2.1 and 2.3 (design D1, D2, D5): what the worker's take and cancel steps do when the
/// order of a sweep or another processor is against them. The production rescue path over one detached InMemory store
/// (<see cref="RescueReplayRig"/>); the two concurrent sweeps are in <see cref="RescueOutcomePostgresRaceTests"/>.
/// </summary>
public sealed class RescueCancelStepTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SweepOnceAsync_ShouldCancelOnlyTheOlderRescue_WhenTwoSweepsEvaluateTwoDropsOfOneContact(bool olderFirst)
    {
        var store = new ProbeConversationStore(new InMemoryConversationStore(), detached: true);
        using var rig = new RescueReplayRig(store);
        var contact = EntityId.New();
        var now = rig.Time.GetUtcNow();
        var older = await rig.SeedDroppedOriginalAsync(contact, droppedAt: now - TimeSpan.FromMinutes(2));
        var newer = await rig.SeedDroppedOriginalAsync(contact, droppedAt: now, createdAt: now - TimeSpan.FromMinutes(1));
        store.EvaluateFirst = olderFirst ? older : newer;
        rig.Time.Advance(Grace);

        // Older first, this sweep still reads the newer drop as untaken and defers; the next one cancels.
        await rig.Worker.SweepOnceAsync(CancellationToken.None);
        await rig.RunAsync(RescueReplayRig.SweepInterval);

        rig.Dials.Should().ContainSingle("the newer drop places its call");
        (await rig.RescueRowsAsync()).Should().ContainSingle().Which.Metadata.Should().Contain(CallbackRescueRow.RescuedFromKey, newer.Value);
        rig.AuditsOf("conversation.callback.cancelled").Should().ContainSingle().Which.Should()
            .Contain("reason", "superseded").And.Contain("other_conversation", newer.Value);
        (await rig.GetAsync(older))!.State.Should().Be(ConversationState.Resolved);
    }

    // Verify P3-5: a newer abnormal drop is not decided until the rescue takes it.

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceTheOlderCall_WhenAPersonClosesTheNewerAbnormalDropInItsGrace()
    {
        using var rig = new RescueReplayRig(new ProbeConversationStore(new InMemoryConversationStore(), detached: true));
        var contact = EntityId.New();
        var now = rig.Time.GetUtcNow();
        var older = await rig.SeedDroppedOriginalAsync(contact, droppedAt: now - TimeSpan.FromMinutes(2));
        var newer = await rig.SeedDroppedOriginalAsync(contact, createdAt: now - TimeSpan.FromMinutes(1));
        await rig.Worker.SweepOnceAsync(CancellationToken.None);
        rig.Dials.Should().BeEmpty("the newer drop is not decided yet");
        (await rig.Store.TryConditionalCloseWrapUpAsync(rig.Tenant, newer, rig.Time.GetUtcNow(), CancellationToken.None)).Should().BeTrue();

        await rig.RunAsync(RescueReplayRig.SweepInterval);

        rig.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("nobody rescued the newer drop, so it ends nothing");
        rig.Dials.Should().ContainSingle();
        (await rig.RescueRowsAsync()).Should().ContainSingle().Which.Metadata.Should().Contain(CallbackRescueRow.RescuedFromKey, older.Value);
    }

    // Verify P3-3: a subscriber's failure must not lose the audit of a cancel that won.

    [Fact]
    public async Task SweepOnceAsync_ShouldAuditTheCancelOnce_WhenPublishingItsStateChangeThrows()
    {
        using var rig = new RescueReplayRig(new ProbeConversationStore(new InMemoryConversationStore(), detached: true));
        var contact = EntityId.New();
        var now = rig.Time.GetUtcNow();
        var older = await rig.SeedDroppedOriginalAsync(contact, droppedAt: now - TimeSpan.FromMinutes(2));
        var newer = await rig.SeedDroppedOriginalAsync(
            contact, createdAt: now - TimeSpan.FromMinutes(1), mutate: static c => c.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true"));
        var published = 0;
        using var subscription = rig.EventBus.Events.Subscribe(_ =>
        {
            published++;
            throw new InvalidOperationException("a subscriber failed");
        });

        await rig.Worker.SweepOnceAsync(CancellationToken.None);

        published.Should().Be(1);
        (await rig.GetAsync(older))!.State.Should().Be(ConversationState.Resolved);
        rig.AuditsOf("conversation.callback.cancelled").Should().ContainSingle("the cancel won its transition")
            .Which.Should().Contain("other_conversation", newer.Value);
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceNoCallAndKeepTheOtherWrite_WhenTheDeferralLosesItsTransition()
    {
        var store = new ProbeConversationStore(new InMemoryConversationStore(), detached: true);
        using var rig = new RescueReplayRig(store);
        var contact = EntityId.New();
        var now = rig.Time.GetUtcNow();
        var original = await rig.SeedDroppedOriginalAsync(
            contact, mutate: static c => c.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true"));
        rig.Time.Advance(Grace);
        await rig.SeedDroppedOriginalAsync(
            contact, createdAt: now + TimeSpan.FromSeconds(10), mutate: static c => c.SetMetadata(CallbackRescueKeys.AgentLegAbnormal, "false"));

        // Another replica records its own attempt between this sweep's read and its deferral write.
        var raced = 0;
        store.BeforeRescueStep = () =>
        {
            if (Interlocked.Increment(ref raced) != 1)
                return;
            store.TryApplyRescueStepAsync(rig.Tenant, original, RescueStepExpectation.PendingWithNoAttemptInFlight(0), new RescueStepChange
            {
                Set = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [CallbackRescueKeys.CallbackAttempts] = "1",
                    [CallbackRescueKeys.DialActionId] = "rescue-of-the-other-replica",
                    [CallbackRescueKeys.DialState] = CallbackRescueDialState.Sending,
                },
            }, CancellationToken.None).GetAwaiter().GetResult().Should().BeTrue();
        };

        await rig.Worker.SweepOnceAsync(CancellationToken.None);
        await rig.SettleAsync();

        raced.Should().Be(2, "the sweep's only write is the deferral");
        rig.Dials.Should().BeEmpty();
        rig.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
        (await rig.GetAsync(original))!.Metadata.Should().Contain(CallbackRescueKeys.DialState, "sending")
            .And.Contain(CallbackRescueKeys.CallbackAttempts, "1").And.NotContainKey(CallbackRescueKeys.NextAttemptAt);
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceTheCallAtOnce_WhenAnUntakenDropCarriesALaterDueTime()
    {
        // Task 2.3 (design D5): the take removes the due time from the row, and this sweep goes on with the copy it loaded
        // before, so the store must hand out copies.
        using var rig = new RescueReplayRig(new ProbeConversationStore(new InMemoryConversationStore(), detached: true));
        var later = (rig.Time.GetUtcNow() + TimeSpan.FromHours(1)).ToString("O", CultureInfo.InvariantCulture);
        var original = await rig.SeedDroppedOriginalAsync(mutate: c => c.SetMetadata(CallbackRescueKeys.NextAttemptAt, later));
        rig.Time.Advance(Grace);

        await rig.Worker.SweepOnceAsync(CancellationToken.None);
        await rig.SettleAsync();

        rig.Dials.Should().ContainSingle("the first call of a drop falls due at the end of its grace");
        (await rig.GetAsync(original))!.Metadata.Should().NotContainKey(CallbackRescueKeys.NextAttemptAt);
    }
}
