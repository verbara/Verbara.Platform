using Microsoft.Extensions.Time.Testing;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Enums;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.8 (design D10, spec "The rescue owns the original until it ends"):
/// the <see cref="CallbackRescueWorker"/> and the <see cref="ConversationTimeoutWorker"/> wrap-up pass driven by one
/// fake clock over one store (<see cref="RescueReplayRig"/> with its timeout worker, both every 5 s of fake time), with
/// the default <c>VoiceRescue</c> options and the 120 s wrap-up timeout. The original's <c>UpdatedAt</c> is the drop and
/// no rescue step bumps it, so every scenario here runs past the timeout: the original stays <c>WrapUp</c> until the
/// rescue ends it, whatever it does meanwhile (three rings, a voice outage, an open circuit). Runs over the InMemory
/// store and over Postgres (<see cref="RescueWrapUpOwnershipPostgresTests"/>).
/// </summary>
public abstract class RescueWrapUpOwnershipTestsBase
{
    private static readonly TimeSpan Ring = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    /// <summary>A fresh conversation store for one test (its own database on Postgres).</summary>
    protected abstract Task<IConversationStore> NewStoreAsync();

    private async Task<RescueReplayRig> RigAsync(
        bool dialableTrunk = true, FakeTimeProvider? time = null, InMemoryAgentLivenessStore? liveness = null,
        InMemoryAgentStore? agents = null) =>
        new(await NewStoreAsync(), dialableTrunk: dialableTrunk, withTimeoutWorker: true, time: time, liveness: liveness,
            agents: agents);

    private static async Task<Conversation> OriginalAsync(RescueReplayRig rig, EntityId id) =>
        (await rig.GetAsync(id)).Should().NotBeNull().And.Subject.As<Conversation>();

    private static async Task<int> FormerAgentWorkAsync(RescueReplayRig rig, Conversation original) =>
        await rig.Store.CountActiveWorkAsync(rig.Tenant, original.Owner!.OwnerId!.Value, CancellationToken.None);

    private static RescueDialEntry InFlight(RescueReplayRig rig, Conversation original) =>
        RescueDialEntry.FromRecord(rig.Tenant, original.ConversationId, original.Metadata)
            .Should().NotBeNull("a call is in flight").And.Subject.As<RescueDialEntry>();

    [Fact]
    public async Task SweepOnceAsync_ShouldKeepTheOriginalInWrapUpUntilTheMaxAttemptsEscalation_WhenThreeCallsRingOut()
    {
        using var rig = await RigAsync();
        var originalId = await rig.SeedDroppedOriginalAsync();
        var drop = rig.Time.GetUtcNow();
        var dialedAt = new List<TimeSpan>();
        var ringing = new Queue<DateTimeOffset>();
        DateTimeOffset? escalatedAt = null;

        await rig.RunAsync(TimeSpan.FromMinutes(11), async () =>
        {
            var now = rig.Time.GetUtcNow();
            if (rig.Dials.Count > dialedAt.Count)
            {
                dialedAt.Add(now - drop);
                ringing.Enqueue(now + Ring);
            }

            var original = await OriginalAsync(rig, originalId);
            if (ringing.TryPeek(out var ringsOutAt) && now >= ringsOutAt)
            {
                ringing.Dequeue();
                var outcome = new Verbara.Platform.Api.Services.RescueDialOutcome(
                    InFlight(rig, original), RescueDialOutcomeClass.NoAnswer, RescueDialClassifier.ReasonNoAnswer, 19, now);
                (await rig.Applier.ApplyOutcomeAsync(outcome, CancellationToken.None)).Should().Be(RescueOutcomeStep.Won);
                await rig.SettleAsync();
                original = await OriginalAsync(rig, originalId);
            }

            original.State.Should().Be(ConversationState.WrapUp,
                $"the rescue owns the original past the 120 s wrap-up timeout (drop + {(now - drop).TotalSeconds} s)");
            if (escalatedAt is null && original.Metadata.ContainsKey(CallbackRescueKeys.CallbackStuck))
                escalatedAt = now;
            if (escalatedAt is null)
                original.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true");
        });

        dialedAt.Should().Equal(
            [TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(115), TimeSpan.FromSeconds(445)],
            "calls at the grace, then 1 min and 5 min after each 30 s ring (VoiceRescue:RetryDelays defaults)");
        (escalatedAt - drop).Should().Be(TimeSpan.FromSeconds(475), "the third ring-out reaches the cap");
        var stuck = await OriginalAsync(rig, originalId);
        stuck.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true")
            .And.NotContainKey(CallbackRescueKeys.PendingCallbackEval);
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle()
            .Which.Should().Contain("reason", "max_attempts");
        rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
        (await rig.Store.ListCallbackStuckAsync(rig.Tenant, CancellationToken.None))
            .Select(c => c.ConversationId).Should().Contain(originalId, "the escalated original waits for the supervisor");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldKeepTheOriginalPendingWithNoAttemptUntilVoiceUnavailable_WhenTheVoiceConnectionIsDownFromTheFirstDueTime()
    {
        using var rig = await RigAsync();
        var originalId = await rig.SeedDroppedOriginalAsync();
        var drop = rig.Time.GetUtcNow();

        await rig.RunAsync(Grace - TimeSpan.FromSeconds(1));
        rig.Connection.State = AmiConnectionState.Disconnected;
        await rig.RunAsync(TimeSpan.FromSeconds(620) - (Grace - TimeSpan.FromSeconds(1)), async () =>
        {
            var original = await OriginalAsync(rig, originalId);
            original.State.Should().Be(ConversationState.WrapUp,
                $"a rescue waiting for its voice connection owns the original (drop + {(rig.Time.GetUtcNow() - drop).TotalSeconds} s)");
            original.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
                .And.NotContainKey(CallbackRescueKeys.CallbackStuck);
            original.Metadata.GetValueOrDefault(CallbackRescueKeys.CallbackAttempts, "0")
                .Should().Be("0", "nothing is persisted while the primary AMI connection is down (design D8)");
        });

        (rig.Time.GetUtcNow() - drop).Should().Be(TimeSpan.FromSeconds(620));
        rig.Dials.Should().BeEmpty();
        await rig.RunAsync(TimeSpan.FromSeconds(5));   // drop + 625 s: the first due time + VoiceRescue:RescueWindow

        var escalated = await OriginalAsync(rig, originalId);
        escalated.State.Should().Be(ConversationState.WrapUp);
        escalated.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle()
            .Which.Should().Contain("reason", "voice_unavailable");

        await rig.RunAsync(TimeSpan.FromMinutes(3));

        (await OriginalAsync(rig, originalId)).State.Should().Be(ConversationState.WrapUp,
            "the wrap-up timeout never closes an escalated original (design D10)");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldKeepTheOriginalPendingUntilVoiceUnavailable_WhenTheFirstCallWasBusyAndTheCircuitOpensAtTheSecondDueTime()
    {
        using var rig = await RigAsync();
        var originalId = await rig.SeedDroppedOriginalAsync();
        var drop = rig.Time.GetUtcNow();
        var secondDue = drop + TimeSpan.FromSeconds(85);   // the busy outcome at drop + 25 s + RetryDelays[0]

        await rig.RunAsync(Grace);
        await rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(700) - Grace, async () =>
        {
            var now = rig.Time.GetUtcNow();
            KeepCircuitOpenFrom(rig, secondDue);
            var original = await OriginalAsync(rig, originalId);
            original.State.Should().Be(ConversationState.WrapUp,
                $"the rescue owns the original, never timeout-closed (drop + {(now - drop).TotalSeconds} s)");
            if (now < secondDue + rig.Rescue.RescueWindow)
            {
                original.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
                    .And.Contain(CallbackRescueKeys.CallbackAttempts, "1", "every call refused by the open circuit is given back")
                    .And.NotContainKey(CallbackRescueKeys.CallbackStuck);
            }
            else
            {
                original.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true",
                    "a due call not sent within VoiceRescue:RescueWindow goes to the supervisor");
            }
        });

        rig.Dials.Should().ContainSingle("the open circuit sends nothing");
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle()
            .Which.Should().Contain("reason", "voice_unavailable");
        (await rig.RescueRowsAsync()).Should().BeEmpty("a refused send removes its rescue row, and the busy dial's is removed");
    }

    [Fact]
    public async Task CountActiveWorkAsync_ShouldCountTheOriginalForTheFormerAgentOnlyDuringTheGrace_WhenTheRescueTakesAWorthyDrop()
    {
        using var rig = await RigAsync();
        var originalId = await rig.SeedDroppedOriginalAsync();
        var original = await OriginalAsync(rig, originalId);
        var drop = rig.Time.GetUtcNow();
        var secondDue = drop + TimeSpan.FromSeconds(85);
        var counts = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        void Record(string phase, int count)
        {
            if (!counts.TryGetValue(phase, out var list))
                counts[phase] = list = [];
            list.Add(count);
        }

        await rig.RunAsync(Grace - TimeSpan.FromSeconds(1), async () => Record("grace", await FormerAgentWorkAsync(rig, original)));
        await rig.RunAsync(TimeSpan.FromSeconds(1));
        rig.Dials.Should().ContainSingle("the worthy drop was taken and called at the grace");
        Record("taken, call in flight", await FormerAgentWorkAsync(rig, original));
        await rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(85) - Grace - TimeSpan.FromSeconds(2),
            async () => Record("taken, next call scheduled", await FormerAgentWorkAsync(rig, original)));
        await rig.RunAsync(rig.Rescue.RescueWindow, async () =>
        {
            KeepCircuitOpenFrom(rig, secondDue);
            Record("taken, refunded calls", await FormerAgentWorkAsync(rig, original));
        });
        await rig.RunAsync(TimeSpan.FromSeconds(5));
        (await OriginalAsync(rig, originalId)).Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
        Record("stuck", await FormerAgentWorkAsync(rig, original));

        counts["grace"].Should().OnlyContain(c => c == 1, "under evaluation and not taken, the drop is still the agent's (design D10)");
        counts["taken, call in flight"].Should().Equal([0]);
        counts["taken, next call scheduled"].Should().OnlyContain(c => c == 0);
        counts["taken, refunded calls"].Should().OnlyContain(c => c == 0, "a refund keeps the take");
        counts["stuck"].Should().Equal([0]);
    }

    [Fact]
    public async Task ProcessTimeoutsAsync_ShouldCloseAnUnworthyDrop120SecondsAfterItsLastUpdate_WhenTheRescueClearedIt()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-21T04:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var liveness = new InMemoryAgentLivenessStore(time);
        var agents = new InMemoryAgentStore();
        using var rig = await RigAsync(time: time, liveness: liveness, agents: agents);
        var originalId = await rig.SeedDroppedOriginalAsync();
        var original = await OriginalAsync(rig, originalId);
        original.SetMetadata("agentLegAbnormal", "false");   // a clean agent leg
        await rig.Store.SaveAsync(original, CancellationToken.None);
        var agentId = original.Owner!.OwnerId!.Value;
        await agents.SaveAsync(new Agent
        {
            AgentId = agentId, TenantId = rig.Tenant, UserId = EntityId.New(), DisplayName = "former",
            State = AgentState.ACW, CreatedAt = time.GetUtcNow(),
        }, CancellationToken.None);
        await liveness.TouchAsync(rig.Tenant, agentId, TimeSpan.FromHours(1), "node-1", CancellationToken.None);
        var drop = original.UpdatedAt!.Value;

        await rig.RunAsync(Grace);
        var cleared = await OriginalAsync(rig, originalId);
        cleared.Metadata.Should().NotContainKey(CallbackRescueKeys.PendingCallbackEval, "a clean drop of a present agent is not worth a rescue");
        cleared.Metadata.Should().NotContainKey(CallbackRescueKeys.CallbackRescueTaken);
        cleared.UpdatedAt.Should().Be(drop, "the clear step does not bump UpdatedAt");
        rig.Dials.Should().BeEmpty();

        await rig.RunAsync(TimeSpan.FromSeconds(120) - Grace);   // drop + 120 s: not yet past the timeout
        (await OriginalAsync(rig, originalId)).State.Should().Be(ConversationState.WrapUp);
        await rig.RunAsync(TimeSpan.FromSeconds(5));             // the first pass past drop + 120 s

        var closed = await OriginalAsync(rig, originalId);
        closed.State.Should().Be(ConversationState.Closed, "an ordinary wrap-up is timeout-closed as today");
        closed.ClosedAt.Should().Be(drop + TimeSpan.FromSeconds(125));
    }

    /// <summary>
    /// Holds Pro's per-node circuit open from <paramref name="from"/> on (5 failures open it for 30 s; it is tripped again
    /// each time its window ends), so every rescue send from then on is skipped <c>CircuitBreakerOpen</c>: never sent, refunded.
    /// </summary>
    private static void KeepCircuitOpenFrom(RescueReplayRig rig, DateTimeOffset from)
    {
        // One second early: the hook runs after that second's sweep, so the circuit is open for the sweep at `from`.
        if (rig.Time.GetUtcNow() < from - TimeSpan.FromSeconds(1))
            return;
        if (rig.Executor.IsCircuitOpen(RescueReplayRig.PrimaryNode))
            return;
        // An open circuit whose window ended stays open until a probe: reset it, then trip it again from closed.
        rig.Executor.ResetCircuit(RescueReplayRig.PrimaryNode);
        for (var failure = 0; failure < 5; failure++)
            rig.Executor.RecordFailure(RescueReplayRig.PrimaryNode);
        rig.Executor.IsCircuitOpen(RescueReplayRig.PrimaryNode).Should().BeTrue("five consecutive failures open the node's circuit");
    }
}

/// <summary>Task 2.8 over the InMemory conversation store.</summary>
public sealed class RescueWrapUpOwnershipInMemoryTests : RescueWrapUpOwnershipTestsBase
{
    /// <inheritdoc />
    protected override Task<IConversationStore> NewStoreAsync() => Task.FromResult<IConversationStore>(new InMemoryConversationStore());
}

/// <summary>Task 2.8 over Postgres (a Testcontainers database with the real migrations, one per test).</summary>
[Trait("Category", "Integration")]
public sealed class RescueWrapUpOwnershipPostgresTests : RescueWrapUpOwnershipTestsBase, IClassFixture<RescuePostgresFixture>
{
    private readonly RescuePostgresFixture _db;

    public RescueWrapUpOwnershipPostgresTests(RescuePostgresFixture db) => _db = db;

    /// <inheritdoc />
    protected override async Task<IConversationStore> NewStoreAsync() => _db.StoreFor(await _db.CreateDatabaseAsync());
}
