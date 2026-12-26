using System.Globalization;
using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="RescueStepStoreContract"/> against <see cref="PostgresConversationStore"/> on a real Postgres (a fresh
/// database per test, every migration applied): rescue-callback-follows-the-dial-outcome task 1.6 (design D11).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRescueStepStoreTests : RescueStepStoreContract, IClassFixture<ConversationClockFixture>
{
    private readonly ConversationClockFixture _fixture;

    public PostgresRescueStepStoreTests(ConversationClockFixture fixture) => _fixture = fixture;

    protected override async Task<IConversationStore> NewStoreAsync() =>
        new PostgresConversationStore(await _fixture.CreateDatabaseAsync());
}

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.6 (design D11): competing processors with <b>separately loaded</b>
/// entities. Each processor is its own <see cref="PostgresConversationStore"/> (two pods over one database), loads the
/// original itself and derives its expectation from what it read; the two steps then run at once. Exactly one wins,
/// and the stored row is the winner's. The last test is the control: today's load-check-save lets both win.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRescueStepRaceTests : IClassFixture<ConversationClockFixture>
{
    private const int Rounds = 40;
    private static readonly string[] s_inFlightStates = ["sending", "accepted", "uncertain"];

    private readonly ConversationClockFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PostgresRescueStepRaceTests(ConversationClockFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private static async Task<(bool A, bool B)> RaceAsync(Func<Task<bool>> a, Func<Task<bool>> b)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ta = Task.Run(async () => { await start.Task; return await a(); });
        var tb = Task.Run(async () => { await start.Task; return await b(); });
        start.SetResult();
        var results = await Task.WhenAll(ta, tb);
        return (results[0], results[1]);
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldLetExactlyOneProcessorPersist_WhenTwoSeparatelyLoadedProcessorsRace()
    {
        var dataSource = await _fixture.CreateDatabaseAsync();
        var podA = new PostgresConversationStore(dataSource);
        var podB = new PostgresConversationStore(dataSource);
        var winsA = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var original = RescueStepStoreContract.NewOriginal();
            await podA.SaveAsync(original, CancellationToken.None);
            var loadedA = (await podA.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
            var loadedB = (await podB.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
            loadedA.Should().NotBeSameAs(loadedB, "each processor holds its own loaded entity");

            var (a, b) = await RaceAsync(
                () => podA.TryApplyRescueStepAsync(
                    RescueStepStoreContract.Tenant, original.ConversationId,
                    RescueStepStoreContract.ExpectationFrom(loadedA, withAttempts: true),
                    RescueStepStoreContract.PersistChange($"rescue-a{round}", 1), CancellationToken.None),
                () => podB.TryApplyRescueStepAsync(
                    RescueStepStoreContract.Tenant, original.ConversationId,
                    RescueStepStoreContract.ExpectationFrom(loadedB, withAttempts: true),
                    RescueStepStoreContract.PersistChange($"rescue-b{round}", 1), CancellationToken.None));

            (a ^ b).Should().BeTrue($"exactly one of the two persists wins (round {round}: A {a}, B {b})");
            var row = (await podA.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
            row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be("1", "one attempt is counted, never two");
            row.Metadata[CallbackRescueKeys.DialActionId].Should().Be(a ? $"rescue-a{round}" : $"rescue-b{round}");
            if (a) winsA++;
        }

        // Not asserted (scheduling decides it); recorded so a run shows both sides won some rounds.
        _output.WriteLine($"persist race: A won {winsA}/{Rounds}, B won {Rounds - winsA}/{Rounds}");
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldLetExactlyOneOfObserverAndDeadlineWin_WhenTheyRaceTheSameAttempt()
    {
        var dataSource = await _fixture.CreateDatabaseAsync();
        var observerPod = new PostgresConversationStore(dataSource);
        var sweepPod = new PostgresConversationStore(dataSource);

        for (var round = 0; round < Rounds; round++)
        {
            var original = RescueStepStoreContract.NewOriginal(new Dictionary<string, string>
            {
                [CallbackRescueKeys.CallbackAttempts] = "1",
                [CallbackRescueKeys.DialActionId] = $"rescue-r{round}",
                [CallbackRescueKeys.DialState] = "accepted",
            });
            await observerPod.SaveAsync(original, CancellationToken.None);
            var byObserver = (await observerPod.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
            var bySweep = (await sweepPod.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;

            RescueStepExpectation InFlight(Conversation loaded) => new()
            {
                Ownership = RescueOwnership.Pending,
                DialActionId = loaded.Metadata[CallbackRescueKeys.DialActionId],
                DialStates = s_inFlightStates,
            };
            RescueStepChange Outcome(string decidedBy) => new()
            {
                Remove = [CallbackRescueKeys.DialActionId, CallbackRescueKeys.DialState],
                Set = new Dictionary<string, string> { ["callbackLastOutcome"] = decidedBy },
            };

            var (observer, sweep) = await RaceAsync(
                () => observerPod.TryApplyRescueStepAsync(
                    RescueStepStoreContract.Tenant, original.ConversationId, InFlight(byObserver), Outcome("busy"), CancellationToken.None),
                () => sweepPod.TryApplyRescueStepAsync(
                    RescueStepStoreContract.Tenant, original.ConversationId, InFlight(bySweep), Outcome("no_outcome"), CancellationToken.None));

            (observer ^ sweep).Should().BeTrue($"exactly one of the outcome and the deadline wins (round {round})");
            var row = (await observerPod.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
            row.Metadata["callbackLastOutcome"].Should().Be(observer ? "busy" : "no_outcome", "the stored row is the winner's");
        }
    }

    [Fact]
    public async Task TryApplyRescueStepAsync_ShouldRefuseTheOldLeadersStep_WhenTheNewLeaderWonAStepAfterItsLoad()
    {
        // Lease hand-off: the old leader loads the original and then loses the lease; the new leader loads it, wins the
        // persist and sends; the old leader resumes and applies the step it had decided from its stale load.
        var dataSource = await _fixture.CreateDatabaseAsync();
        var oldLeader = new PostgresConversationStore(dataSource);
        var newLeader = new PostgresConversationStore(dataSource);
        var original = RescueStepStoreContract.NewOriginal(new Dictionary<string, string>
        {
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
        });
        await oldLeader.SaveAsync(original, CancellationToken.None);

        var staleLoad = (await oldLeader.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;

        var freshLoad = (await newLeader.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
        var newWon = await newLeader.TryApplyRescueStepAsync(
            RescueStepStoreContract.Tenant, original.ConversationId,
            RescueStepStoreContract.ExpectationFrom(freshLoad, withAttempts: true),
            RescueStepStoreContract.PersistChange("rescue-new", 1), CancellationToken.None);
        var accepted = await newLeader.TryApplyRescueStepAsync(
            RescueStepStoreContract.Tenant, original.ConversationId,
            new RescueStepExpectation { Ownership = RescueOwnership.Pending, DialActionId = "rescue-new", DialStates = ["sending"] },
            new RescueStepChange { Set = new Dictionary<string, string> { [CallbackRescueKeys.DialState] = "accepted" } },
            CancellationToken.None);

        var oldPersist = await oldLeader.TryApplyRescueStepAsync(
            RescueStepStoreContract.Tenant, original.ConversationId,
            RescueStepStoreContract.ExpectationFrom(staleLoad, withAttempts: true),
            RescueStepStoreContract.PersistChange("rescue-old", 1), CancellationToken.None);
        // A voice_unavailable escalation decided from the stale load (no attempt in flight, attempts 0) loses too.
        var oldEscalate = await oldLeader.TryApplyRescueStepAsync(
            RescueStepStoreContract.Tenant, original.ConversationId,
            RescueStepStoreContract.ExpectationFrom(staleLoad, withAttempts: true),
            new RescueStepChange
            {
                Remove = [CallbackRescueKeys.PendingCallbackEval],
                Set = new Dictionary<string, string> { [CallbackRescueKeys.CallbackStuck] = "true" },
            },
            CancellationToken.None);

        newWon.Should().BeTrue();
        accepted.Should().BeTrue();
        oldPersist.Should().BeFalse("the attempt the old leader read as absent is in flight now");
        oldEscalate.Should().BeFalse("the old leader's escalation was decided from a row that changed under it");
        var row = (await newLeader.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
        row.Metadata[CallbackRescueKeys.DialActionId].Should().Be("rescue-new");
        row.Metadata[CallbackRescueKeys.DialState].Should().Be("accepted");
        row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be("1");
        row.Metadata[CallbackRescueKeys.PendingCallbackEval].Should().Be("true");
        row.Metadata.Should().NotContainKey(CallbackRescueKeys.CallbackStuck);
    }

    [Fact]
    public async Task LoadCheckSave_ShouldLetBothProcessorsPersist_WhenTheyRaceWithoutTheConditionalStep()
    {
        // Control for the race tests above: the shape today's worker writes with (CallbackRescueWorker.cs:249-251, a
        // check on the loaded entity, then a whole-row SaveAsync). Two separately loaded processors both pass the check,
        // both save, and the second save erases the first's attempt record: two dials for one counted attempt. The same
        // interleaving through TryApplyRescueStepAsync lets one win (the first test), so that test can tell the two apart.
        var dataSource = await _fixture.CreateDatabaseAsync();
        var podA = new PostgresConversationStore(dataSource);
        var podB = new PostgresConversationStore(dataSource);
        var original = RescueStepStoreContract.NewOriginal();
        await podA.SaveAsync(original, CancellationToken.None);

        var loadedA = (await podA.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
        var loadedB = (await podB.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
        static bool NoAttemptInFlight(Conversation c) => !c.Metadata.ContainsKey(CallbackRescueKeys.DialActionId);

        var aPassed = NoAttemptInFlight(loadedA);
        var bPassed = NoAttemptInFlight(loadedB);
        foreach (var (pod, loaded, actionId) in new[] { (podA, loadedA, "rescue-a"), (podB, loadedB, "rescue-b") })
        {
            foreach (var (key, value) in RescueStepStoreContract.PersistChange(actionId, 1).Set)
                loaded.SetMetadata(key, value);
            await pod.SaveAsync(loaded, CancellationToken.None);
        }

        aPassed.Should().BeTrue();
        bPassed.Should().BeTrue("both processors' checks read the same pre-attempt row: both would dial");
        var row = (await podA.GetByIdAsync(RescueStepStoreContract.Tenant, original.ConversationId, CancellationToken.None))!;
        row.Metadata[CallbackRescueKeys.DialActionId].Should().Be("rescue-b", "the second whole-row save erased A's record");
        row.Metadata[CallbackRescueKeys.CallbackAttempts].Should().Be(
            1.ToString(CultureInfo.InvariantCulture), "two dials, one counted attempt");
    }
}
