using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 2.4 (design D6), over Postgres, where every read loads its own entities: the deadline's
/// link of a leg that is up. The race runs two replicas whose clocks straddle the stale bound; its widened-window control and
/// the repeat-under-load count are recorded in the change's evidence.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RescueDeadlineLinkPostgresTests(RescuePostgresFixture db) : IClassFixture<RescuePostgresFixture>
{
    private const int Rounds = 5;
    private const string Enqueued = "conversation.callback.enqueued";
    private const string Escalated = "conversation.callback.escalated";

    [Fact]
    public async Task Deadline_ShouldResolveOrEscalateOnceAndKeepTheRow_WhenALinkRetryRacesTheStaleBound()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var database = await db.CreateDatabaseAsync();
            var queue = EntityId.New();
            var storeOfA = new ProbeConversationStore(db.StoreFor(database), detached: false) { BeforeRescueLink = LinkFails };
            var storeOfB = new ProbeConversationStore(db.StoreFor(database), detached: false) { BeforeRescueLink = LinkFails };
            using var a = new RescueReplayRig(storeOfA, queueId: queue, callSessions: Substitute.For<ICallSessionManager>());
            using var b = new RescueReplayRig(storeOfB, queueId: queue, callSessions: Substitute.For<ICallSessionManager>());
            a.Connection.OnGetVar = b.Connection.OnGetVar = static _ => new GetVarResponse { Response = "Success", Value = "Up" };
            var originalId = await a.SeedDroppedOriginalAsync();
            await a.RunAsync(TimeSpan.FromSeconds(25));
            var entry = RescueDialEntry.FromRecord(a.Tenant, originalId, (await a.GetAsync(originalId))!.Metadata)!;
            await a.RunAsync(entry.StartedAt + TimeSpan.FromSeconds(119) - a.Time.GetUtcNow());
            (await a.GetAsync(originalId))!.Metadata.Should().Contain(CallbackRescueKeys.DialActionId, entry.ActionId, "no link succeeded yet");
            a.Time.Advance(TimeSpan.FromSeconds(1));                                              // inside the bound (122 s)
            b.Time.Advance(entry.StartedAt + TimeSpan.FromSeconds(125) - b.Time.GetUtcNow());     // past it
            // Both sweeps hold the row as unlinked: A's link waits until B has read it. From there the two are free.
            var readByB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            storeOfB.OnRead(entry.RescueId, (_, _) => readByB.TrySetResult());
            storeOfA.BeforeRescueLink = () => readByB.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();

            await RescueOutcomePostgresRaceTests.RaceAsync(
                async () => { await a.Worker.SweepOnceAsync(CancellationToken.None); return true; },
                async () => { await b.Worker.SweepOnceAsync(CancellationToken.None); return true; });
            a.Time.Advance(a.Rescue.RowSettle);
            b.Time.Advance(b.Rescue.RowSettle);
            await a.SettleAsync();
            await b.SettleAsync();

            var enqueued = a.AuditsOf(Enqueued).Concat(b.AuditsOf(Enqueued)).ToList();
            var escalated = a.AuditsOf(Escalated).Concat(b.AuditsOf(Escalated)).ToList();
            (enqueued.Count + escalated.Count).Should().Be(1,
                $"exactly one of enqueued and escalated for the attempt (round {round}: {enqueued.Count} and {escalated.Count})");
            var row = (await a.GetAsync(entry.RescueId))!;
            row.Should().NotBeNull($"the leg is up, so its row is never removed (round {round})");
            row.State.Should().Be(ConversationState.Queued);
            row.VoiceLinkedId.Should().Be(entry.ChannelId, "A's link succeeded, whichever sweep decided");
            var original = (await a.GetAsync(originalId))!;
            original.Metadata.Should().NotContainKeys(CallbackRescueKeys.DialRecord);
            if (enqueued.Count == 1)
            {
                original.State.Should().Be(ConversationState.Resolved);
                original.Metadata.Should().NotContainKey(CallbackRescueKeys.CallbackStuck);
            }
            else
            {
                original.State.Should().Be(ConversationState.WrapUp);
                original.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
                escalated[0].Should().Contain("reason", "no_outcome").And.Contain("rescue_conversation", entry.RescueId.Value);
            }
        }
    }

    [Fact]
    public async Task Deadline_ShouldResolveAndRemoveTheOrphanRow_WhenAnotherConversationHoldsTheCallThatIsUp()
    {
        using var call = await DialedRescue.CreateAsync(db.StoreFor(await db.CreateDatabaseAsync()));
        var holder = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = call.Rig.Tenant,
            ContactId = EntityId.New(),
            Channel = ChannelType.Voice,
            State = ConversationState.Queued,
            VoiceLinkedId = call.Entry.ChannelId,
            CreatedAt = call.Rig.Time.GetUtcNow(),
            UpdatedAt = call.Rig.Time.GetUtcNow(),
        };
        await call.Store.SaveAsync(holder, CancellationToken.None);
        call.LegIs("Up");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        (await call.OriginalAsync()).State.Should().Be(ConversationState.Resolved);
        call.Rig.AuditsOf(Enqueued).Should().ContainSingle();
        call.Rig.AuditsOf(Escalated).Should().BeEmpty();
        (await call.RowAsync()).Should().BeNull("the holder tracks the call, so the unlinked rescue row is an orphan");
        (await call.Rig.GetAsync(holder.ConversationId))!.VoiceLinkedId.Should().Be(call.Entry.ChannelId);
    }

    private static void LinkFails() => throw RescueOutcomeSurvivalTests.Blip();
}
