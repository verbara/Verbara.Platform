using NSubstitute;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups, verify P2-1: across a lease hand-off the old leader reads the agent of an ordinary wrap-up
/// alive and stalls; the new leader reads it gone, takes the drop, dials and hears busy. The old leader's clear then runs on
/// a pending row with no attempt in flight, and must not wipe a rescue it did not see being taken.
/// </summary>
public sealed class RescueUnworthyClearTests
{
    internal static async Task AssertTheTakenRescueGoesOnAsync(IConversationStore oldStore, IConversationStore newStore)
    {
        var queue = EntityId.New();
        using var newLeader = new RescueReplayRig(newStore, queueId: queue);
        var liveness = Substitute.For<IAgentLivenessStore>();
        using var oldLeader = new RescueReplayRig(oldStore, queueId: queue, time: newLeader.Time, liveness: liveness);
        var original = await newLeader.SeedDroppedOriginalAsync(
            mutate: static c => c.SetMetadata(CallbackRescueKeys.AgentLegAbnormal, "false"));
        newLeader.Time.Advance(TimeSpan.FromSeconds(25));
        liveness.IsAliveAsync(default, default, default).ReturnsForAnyArgs(async _ =>
        {
            await newLeader.Worker.SweepOnceAsync(CancellationToken.None);
            await newLeader.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"));
            return true;
        });

        await oldLeader.Worker.SweepOnceAsync(CancellationToken.None);

        newLeader.AuditsOf("conversation.callback.failed").Should().ContainSingle("the new leader took the drop, dialed and heard busy");
        (await newLeader.GetAsync(original))!.Metadata.Should().Contain(
                CallbackRescueKeys.PendingCallbackEval, "true", "a taken rescue is never cleared as an ordinary wrap-up")
            .And.ContainKey(CallbackRescueKeys.NextAttemptAt);
        await newLeader.RunAsync(TimeSpan.FromSeconds(65));
        newLeader.Dials.Should().HaveCount(2, "the busy customer is called a second time");
        oldLeader.Dials.Should().BeEmpty();
    }

    [Fact]
    public Task SweepOnceAsync_ShouldNotClear_WhenAnotherReplicaTookTheDropAfterThisOneReadItsAgentAlive()
    {
        var inner = new InMemoryConversationStore();
        return AssertTheTakenRescueGoesOnAsync(new ProbeConversationStore(inner, detached: true), new ProbeConversationStore(inner, detached: true));
    }
}

/// <summary>The same hand-off over Postgres, each leader with its own store.</summary>
[Trait("Category", "Integration")]
public sealed class RescueUnworthyClearPostgresTests(RescuePostgresFixture db) : IClassFixture<RescuePostgresFixture>
{
    [Fact]
    public async Task SweepOnceAsync_ShouldNotClear_WhenAnotherReplicaTookTheDropAfterThisOneReadItsAgentAlive()
    {
        var database = await db.CreateDatabaseAsync();
        await RescueUnworthyClearTests.AssertTheTakenRescueGoesOnAsync(db.StoreFor(database), db.StoreFor(database));
    }
}
